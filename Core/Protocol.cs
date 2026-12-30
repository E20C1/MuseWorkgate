using System.Text.Json;
using System.Text.Json.Serialization;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

namespace Muse;

public sealed record Request(string Session, Guid Id, long Issued, string Operation, string? Candidate)
{
    public static Request Create(string session, string? candidate) =>
        new(session, Guid.NewGuid(), DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            candidate == null ? "json.validate" : "json.preview", candidate);
}

// One verifier per ephemeral TLS certificate. A new session invalidates all prior signatures.
public sealed class Session(string fingerprint, byte[] publicKey)
{
    private readonly Ed25519PublicKeyParameters signer = new(publicKey, 0);
    private readonly HashSet<Guid> seen = [];
    private static readonly JsonSerializerOptions Strict = new() {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public Request? Verify(byte[] body, byte[] signature, long now)
    {
        if (body.Length > Inspection.MaxRequest || signature.Length != 64) return null;
        var verifier = new Ed25519Signer();
        verifier.Init(false, signer);
        verifier.BlockUpdate(body, 0, body.Length);
        if (!verifier.VerifySignature(signature)) return null;
        try
        {
            using var document = Inspection.Parse(body, default);
            var data = document.RootElement;
            if (data.ValueKind != JsonValueKind.Object || data.EnumerateObject().Count() != 5) return null;
            var r = data.Deserialize<Request>(Strict);
            if (r == null || r.Session != fingerprint || r.Id == Guid.Empty ||
                r.Issued < now - 60 || r.Issued > now + 10 ||
                !(r.Operation == "json.validate" && r.Candidate == null ||
                  r.Operation == "json.preview" && r.Candidate != null)) return null;
            lock (seen) return seen.Count < 1024 && seen.Add(r.Id) ? r : null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or InvalidOperationException) { return null; }
    }
}
