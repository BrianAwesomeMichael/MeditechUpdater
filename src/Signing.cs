using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MeditechUpdater;

/// <summary>
/// Every installer the updater runs must be signed on the build PC. The signature covers
/// "&lt;AppId&gt;|windows|&lt;version&gt;|&lt;sha256 of the installer&gt;" (ECDSA P-256, SHA-256), so someone who can change
/// files on the web server, or on the network (it's plain http), still can't make PCs run anything.
/// The private key stays on the build PC; <see cref="PublicKey"/> is its public half.
/// (Same key and format MeditechSync's built-in updater used.)
/// </summary>
static class Signing
{
    /// <summary>SubjectPublicKeyInfo, base64. Changing it means every PC needs the updater reinstalled by hand.</summary>
    const string PublicKey = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE1KF6QTq/7lI5DysOpJkOyZRTY3L5kex9NsTR6T6AQI8vQC7FADhoS1Jy5C6nig1MIWMB9VEN2FLzXda6v71zPw==";

    static byte[] Payload(string appId, string version, string sha) =>
        Encoding.UTF8.GetBytes($"{appId}|windows|{version}|{sha}");

    public static bool Verify(string appId, string version, string sha, string signatureB64)
    {
        try
        {
            using var ec = ECDsa.Create();
            ec.ImportSubjectPublicKeyInfo(Convert.FromBase64String(PublicKey), out _);
            return ec.VerifyData(Payload(appId, version, sha), Convert.FromBase64String(signatureB64), HashAlgorithmName.SHA256);
        }
        catch { return false; }
    }

    public static string Sha256(string path)
    {
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }

    /// <summary>--keygen &lt;folder&gt;: makes the key pair, once. Never overwrites: PCs only trust the key they have.</summary>
    public static int KeyGen(string dir)
    {
        Directory.CreateDirectory(dir);
        var priv = Path.Combine(dir, "update-signing-key.pem");
        if (File.Exists(priv)) return 2;
        using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        File.WriteAllText(priv, ec.ExportPkcs8PrivateKeyPem());
        File.WriteAllText(Path.Combine(dir, "update-signing-key.pub.txt"), Convert.ToBase64String(ec.ExportSubjectPublicKeyInfo()));
        return 0;
    }

    /// <summary>--sign &lt;appId&gt; &lt;installer&gt; &lt;version&gt; &lt;key.pem&gt; &lt;out.json&gt; (publish.ps1).
    /// Exit 3: that key isn't the one PCs trust.</summary>
    public static int Sign(string appId, string file, string version, string keyPem, string outJson)
    {
        version = Version.Parse(version).ToString(3);
        var sha = Sha256(file);
        using var ec = ECDsa.Create();
        ec.ImportFromPem(File.ReadAllText(keyPem));
        if (Convert.ToBase64String(ec.ExportSubjectPublicKeyInfo()) != PublicKey) return 3;
        var sig = Convert.ToBase64String(ec.SignData(Payload(appId, version, sha), HashAlgorithmName.SHA256));

        using var fs = File.Create(outJson);
        using var w = new Utf8JsonWriter(fs);
        w.WriteStartObject();
        w.WriteString("app", appId);
        w.WriteString("version", version);
        w.WriteString("sha256", sha);
        w.WriteNumber("size", new FileInfo(file).Length);
        w.WriteString("signature", sig);
        w.WriteEndObject();
        return 0;
    }
}
