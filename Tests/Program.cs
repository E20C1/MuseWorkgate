using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Muse;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;

internal static class Program
{
    static int count;
    static void Check(bool value, string name)
    {
        if (!value) throw new InvalidOperationException(name);
        Console.WriteLine($"PASS {++count:D2} {name}");
    }

    [STAThread]
    static int Main(string[] args)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Startup += async (_, _) =>
        {
            try
            {
                Local();
                await Network(limit.Token);
                await Desktop(args, limit.Token);
                Console.WriteLine($"PASS {count} checks");
                app.Shutdown(0);
            }
            catch (Exception e)
            {
                Console.Error.WriteLine(e.GetType().Name + " at check " + (count + 1));
                app.Shutdown(1);
            }
        };
        return app.Run();
    }

    static void Local()
    {
        Summary Inspect(string s, string? p = null) => Inspection.Inspect(Encoding.UTF8.GetBytes(s),
            p == null ? null : Encoding.UTF8.GetBytes(p), default).Result;
        Check(Inspect(Inspection.Demo).Status == "VALID", "valid");
        Check(Inspect("{\n!").Line == 2, "error location");
        Check(Inspect("""[{"a":1,"\u0061":2}]""").Status == "DUPLICATE_KEY", "duplicate after decoding");
        Check(Inspect(Inspection.Demo, Inspection.Example) == new Summary("PREVIEW", 1, 1, 1), "summary");
        Check(Inspect("""{"x":[1,2]}""", """{"x":[2,1]}""").Changed == 1, "array order");
        Check(Inspect("{}", "[]").Status == "OBJECT_REQUIRED", "root type");
        Check(Inspect("{}", "{").Status == "INVALID_CANDIDATE", "invalid candidate");
        Check(Inspect(new string('[',65) + new string(']',65)).Status == "INVALID_JSON", "depth");
        Check(Inspect("1".PadRight(Inspection.MaxFile)).Status == "VALID", "limit");
        Check(Inspect("1".PadRight(Inspection.MaxFile + 1)).Status == "TOO_LARGE", "oversize");
        Check(Receiver.IsTailAddress(new IPAddress(new byte[] { 100, 64, 0, 1 })) && !Receiver.IsTailAddress(IPAddress.Loopback),
            "address family");
        var file = Path.Combine(Path.GetTempPath(), $"試験 {Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(file, Inspection.Demo);
            var t = Target.Select(file);
            Check(t.Snapshot().SequenceEqual(File.ReadAllBytes(file)), "unicode path");
            File.WriteAllText(file, "{}");
            bool rejected = false;
            try { t.Snapshot(); } catch (IOException) { rejected = true; }
            Check(rejected && File.ReadAllText(file) == "{}", "changed target rejected without writes");
        }
        finally { File.Delete(file); }
    }

    static async Task Network(CancellationToken token)
    {
        var key = new Ed25519PrivateKeyParameters(new SecureRandom());
        int calls = 0;
        var receiver = await Receiver.StartAsync(key.GeneratePublicKey().GetEncoded(),
            (_, _) => { calls++; return Task.FromResult(new Summary("DENIED")); }, loopback:true);
        var url = receiver.Url + "/v1/review";
        using var client = new HttpClient(new HttpClientHandler {
            UseProxy = false, AllowAutoRedirect = false,
            ServerCertificateCustomValidationCallback = (_, cert, _, _) =>
                cert?.GetCertHashString(HashAlgorithmName.SHA256) == receiver.Fingerprint
        });
        async Task<HttpStatusCode> Send(Request request, bool alter = false)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(request);
            var signer = new Ed25519Signer();
            signer.Init(true, key);
            signer.BlockUpdate(bytes, 0, bytes.Length);
            var signature = signer.GenerateSignature();
            if (alter) signature[0] ^= 1;
            using var body = new ByteArrayContent(bytes);
            body.Headers.Add("X-Muse-Signature", Convert.ToBase64String(signature));
            using var response = await client.PostAsync(url, body, token);
            return response.StatusCode;
        }
        var job = Request.Create(receiver.Fingerprint, null);
        try
        {
            Check(await Send(job, true) == HttpStatusCode.Forbidden, "invalid signature");
            Check(await Send(job with { Session = "other" }) == HttpStatusCode.Forbidden, "wrong session");
            Check(await Send(job with { Operation = "unknown" }) == HttpStatusCode.Forbidden, "unknown operation");
            Check(await Send(job with { Issued = 0 }) == HttpStatusCode.Forbidden && calls == 0, "expired");
            Check(await Send(job) == HttpStatusCode.OK && calls == 1, "authenticated dispatch");
            Check(await Send(job) == HttpStatusCode.Forbidden && calls == 1, "replay denied");
        }
        finally { await receiver.DisposeAsync(); }
        bool closed = false;
        try { await Send(job); } catch (HttpRequestException) { closed = true; }
        Check(closed, "listener closed");
    }

    static async Task Desktop(string[] args, CancellationToken token)
    {
        var w = new MainWindow();
        var root = (FrameworkElement)w.Content;
        root.Measure(new Size(860,760));
        root.Arrange(new Rect(0,0,860,760));
        root.UpdateLayout();
        if (args is ["--snapshot", var destination])
        {
            var bmp = new RenderTargetBitmap(860,760,96,96,PixelFormats.Pbgra32);
            bmp.Render(root);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bmp));
            using var stream = File.Create(destination);
            encoder.Save(stream);
        }
        T Element<T>(string name) where T : FrameworkElement => (T)w.FindName(name);
        void Click(string name) => Element<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        async Task Pump()
        {
            for (int i=0;i<60 && !Element<StackPanel>("Actions").IsEnabled;i++) await Task.Delay(20,token);
            await Dispatcher.Yield(DispatcherPriority.Background);
        }
        var log = Element<ListBox>("History");
        var panel = Element<Border>("Approval");
        Check(!Element<Button>("StopButton").IsEnabled && log.Items.Count == 0, "starts stopped");
        Click("Validate");
        Check(panel.Visibility == Visibility.Visible && log.Items.Count == 0, "await consent");
        Click("Reject"); await Pump();
        Check(log.Items[0]?.ToString()?.EndsWith("DENIED") == true, "reject");
        Click("Preview"); Click("Allow"); await Pump();
        Check(log.Items[0]?.ToString()?.EndsWith("PREVIEW") == true, "allow one");
        Click("Validate"); Check(panel.Visibility == Visibility.Visible, "no remembered consent");
        Click("Allow"); Click("StopButton"); await Pump();
        Check(log.Items[0]?.ToString()?.EndsWith("CANCELLED") == true, "stop wins");
        w.Close();
    }
}
