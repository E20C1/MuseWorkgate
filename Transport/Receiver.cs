using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;
using System.Net;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Muse;

public sealed class Receiver : IAsyncDisposable
{
    private readonly WebApplication server;
    private readonly X509Certificate2 certificate;
    private readonly CancellationTokenSource lifetime = new(TimeSpan.FromMinutes(30));
    public CancellationToken Stopping => lifetime.Token;
    public string Fingerprint { get; }
    public IPAddress Address { get; }
    public string Url => server.Urls.Single();
    public static IPAddress? TailAddress() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == OperationalStatus.Up &&
            n.Name.Equals("Tailscale", StringComparison.OrdinalIgnoreCase) &&
            n.Description.Contains("Tailscale", StringComparison.OrdinalIgnoreCase))
        .SelectMany(n => n.GetIPProperties().UnicastAddresses)
        .Select(a => a.Address).FirstOrDefault(IsTailAddress);

    public static bool IsTailAddress(IPAddress a) =>
        a.GetAddressBytes() is [100, >= 64 and <= 127, _, _];

    public static async Task<Receiver> StartAsync(byte[] key,
        Func<Request, CancellationToken, Task<Summary>> handle, bool loopback = false)
    {
        if (key.Length != 32 || !Org.BouncyCastle.Math.EC.Rfc8032.Ed25519.ValidatePublicKeyFull(key, 0))
            throw new ArgumentException("Invalid public key");
        var address = loopback ? IPAddress.Loopback : TailAddress() ?? throw new IOException("Tailscale");
        var receiver = new Receiver(address, key, handle);
        try
        {
            using var start = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await receiver.server.StartAsync(start.Token);
            return receiver;
        }
        catch { await receiver.DisposeAsync(); throw; }
    }

    private Receiver(IPAddress address, byte[] key, Func<Request, CancellationToken, Task<Summary>> handle)
    {
        Address = address;
        using var signing = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var csr = new CertificateRequest("CN=MuseWorkgate", signing, HashAlgorithmName.SHA256);
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(address);
        csr.CertificateExtensions.Add(san.Build());
        using var temporary = csr.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(31));
        // Windows Schannel needs a key container. Do not persist it past certificate disposal.
        byte[] bundle = temporary.Export(X509ContentType.Pfx);
        try { certificate = X509CertificateLoader.LoadPkcs12(bundle, null, X509KeyStorageFlags.UserKeySet); }
        finally { CryptographicOperations.ZeroMemory(bundle); }
        Fingerprint = certificate.GetCertHashString(HashAlgorithmName.SHA256);
        var session = new Session(Fingerprint, key);
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions {
            Args = [], ContentRootPath = AppContext.BaseDirectory
        });
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.AddServerHeader = false;
            k.Limits.MaxConcurrentConnections = 4;
            k.Limits.MaxRequestBodySize = Inspection.MaxRequest;
            k.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(5);
            k.Listen(address, 0, listen => {
                listen.Protocols = HttpProtocols.Http1;
                listen.UseHttps(certificate);
            });
        });
        server = builder.Build();
        int busy = 0;
        server.MapPost("/v1/review", async (HttpContext context) =>
        {
            var req = context.Request;
            if (lifetime.IsCancellationRequested || context.Connection.RemoteIpAddress is not {} peer ||
                !(IPAddress.IsLoopback(address) ? IPAddress.IsLoopback(peer) : IsTailAddress(peer) && address.Equals(TailAddress())))
                return Results.StatusCode(403);
            if (req.QueryString.HasValue || req.ContentLength is not (> 0 and <= Inspection.MaxRequest) ||
                req.Headers["X-Muse-Signature"].Count != 1) return Results.BadRequest();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, lifetime.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            var bytes = new byte[req.ContentLength.Value];
            await req.Body.ReadExactlyAsync(bytes, timeout.Token);
            var sig = new byte[64];
            if (!Convert.TryFromBase64String(req.Headers["X-Muse-Signature"].ToString(), sig, out var count) || count != 64)
                return Results.StatusCode(403);
            var request = session.Verify(bytes, sig, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            if (request == null) return Results.StatusCode(403);
            if (Interlocked.Exchange(ref busy, 1) != 0) return Results.Conflict();
            try
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(75));
                var result = await handle(request, timeout.Token);
                timeout.Token.ThrowIfCancellationRequested();
                return Results.Json(result);
            }
            finally { Volatile.Write(ref busy, 0); }
        });
    }

    public async ValueTask DisposeAsync()
    {
        await lifetime.CancelAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        try { await server.StopAsync(timeout.Token); }
        finally { await server.DisposeAsync(); certificate.Dispose(); lifetime.Dispose(); }
    }
}
