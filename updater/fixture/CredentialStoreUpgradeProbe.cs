#if LICENSE_UPGRADE_FIXTURE
using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

internal static class CredentialStoreUpgradeProbe
{
    internal static bool Verify(string root, bool seedAllowed)
    {
        const string username = "m10b-fixture";
        const int channel = 3;
        var store = new CredentialStore(Path.Combine(root, "campus-credentials-fixture"));
        string expected = Path.Combine(root, "campus-credential-sha256.txt");
        if (!File.Exists(expected))
        {
            if (!seedAllowed || File.Exists(store.FilePath)) return false;
            byte[] secret = new byte[32];
            using (var random = RandomNumberGenerator.Create())
                random.GetBytes(secret);
            try
            {
                var synthetic = new SavedCredential { Username = username, Password = Convert.ToBase64String(secret), Channel = channel };
                store.Save(synthetic);
                File.WriteAllLines(expected, new[] { CipherDigest(store.FilePath), ValueDigest(synthetic.Password) });
            }
            finally { Array.Clear(secret, 0, secret.Length); }
        }
        var saved = store.Load();
        var fingerprints = File.ReadAllLines(expected);
        return fingerprints.Length == 2 && saved != null && saved.Username == username && saved.Channel == channel &&
            fingerprints[0] == CipherDigest(store.FilePath) && fingerprints[1] == ValueDigest(saved.Password);
    }

    private static string CipherDigest(string path)
    {
        using (var stream = File.OpenRead(path))
        using (var hash = SHA256.Create())
            return Convert.ToBase64String(hash.ComputeHash(stream));
    }

    private static string ValueDigest(string value)
    {
        var bytes = Encoding.ASCII.GetBytes(value);
        try
        {
            using (var hash = SHA256.Create())
                return Convert.ToBase64String(hash.ComputeHash(bytes));
        }
        finally { Array.Clear(bytes, 0, bytes.Length); }
    }
}
#endif
