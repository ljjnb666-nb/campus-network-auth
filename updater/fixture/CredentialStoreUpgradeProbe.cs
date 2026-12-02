#if LICENSE_UPGRADE_FIXTURE
using System;
using System.IO;
using System.Security.Cryptography;

internal static class CredentialStoreUpgradeProbe
{
    internal static bool Verify(string root, bool seedAllowed)
    {
        var store = new CredentialStore(Path.Combine(root, "campus-credentials-fixture"));
        string expected = Path.Combine(root, "campus-ciphertext-sha256.txt");
        var synthetic = new SavedCredential { Username = "m10b-fixture", Password = "isolated-fixture-secret", Channel = 3 };
        if (!File.Exists(expected))
        {
            if (!seedAllowed || File.Exists(store.FilePath)) return false;
            store.Save(synthetic);
            File.WriteAllText(expected, Digest(store.FilePath));
        }
        var saved = store.Load();
        return saved != null && saved.Username == synthetic.Username && saved.Password == synthetic.Password &&
            saved.Channel == synthetic.Channel && File.ReadAllText(expected) == Digest(store.FilePath);
    }

    private static string Digest(string path)
    {
        using (var stream = File.OpenRead(path))
        using (var hash = SHA256.Create())
            return Convert.ToBase64String(hash.ComputeHash(stream));
    }
}
#endif
