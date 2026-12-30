using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Muse;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;

if (args.Length > 1)
{
    Console.Error.WriteLine("ReviewClient [変更候補.json]");
    return 2;
}
try
{
    string? candidate = null;
    if (args.Length == 1)
    {
        using var input = File.OpenRead(args[0]);
        if (input.Length > Inspection.MaxRequest) return 2;
        byte[] data = new byte[input.Length];
        input.ReadExactly(data);
        candidate = new System.Text.UTF8Encoding(false, true).GetString(data);
    }
    var privateKey = new Ed25519PrivateKeyParameters(new SecureRandom());
    Console.WriteLine("所有者に別経路で渡す今回の公開鍵");
    Console.WriteLine(Convert.ToBase64String(privateKey.GeneratePublicKey().GetEncoded()));
    Console.WriteLine("所有者から受け取った接続情報（URL と証明書の指紋）を入力");
    string[] parts = (Console.ReadLine() ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
    if (parts.Length != 2 || !Uri.TryCreate(parts[0], UriKind.Absolute, out var uri) ||
        uri.Scheme != "https" || uri.PathAndQuery != "/" || uri.UserInfo.Length != 0 ||
        !IPAddress.TryParse(uri.Host, out var ip) ||
        ip.GetAddressBytes() is not [100, >= 64 and <= 127, _, _] || parts[1].Length != 64) return 2;
    var msg = Request.Create(parts[1], candidate);
    var bytes = JsonSerializer.SerializeToUtf8Bytes(msg);
    if (bytes.Length > Inspection.MaxRequest) return 2;
    var sign = new Ed25519Signer();
    sign.Init(true, privateKey);
    sign.BlockUpdate(bytes, 0, bytes.Length);
    using var client = new HttpClient(new HttpClientHandler {
        UseProxy = false, AllowAutoRedirect = false, UseCookies = false,
        ServerCertificateCustomValidationCallback = (_, cert, _, _) =>
            cert?.GetCertHashString(HashAlgorithmName.SHA256) == parts[1]
    }) { Timeout = TimeSpan.FromSeconds(80), MaxResponseContentBufferSize = 4096 };
    using var body = new ByteArrayContent(bytes);
    body.Headers.Add("X-Muse-Signature", Convert.ToBase64String(sign.GenerateSignature()));
    using var reply = await client.PostAsync(new Uri(uri, "/v1/review"), body);
    reply.EnsureSuccessStatusCode();
    var result = JsonSerializer.Deserialize<Summary>(await reply.Content.ReadAsByteArrayAsync(),
        JsonSerializerOptions.Web) ?? throw new JsonException();
    Console.WriteLine(JsonSerializer.Serialize(result));
    return 0;
}
catch (Exception)
{
    Console.Error.WriteLine("依頼できませんでした。ファイル、接続情報、受付状態、有効期限を確認してください。");
    return 1;
}
