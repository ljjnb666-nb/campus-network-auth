#if LICENSE_UPGRADE_FIXTURE
using System;
using System.IO;
using System.Security.Cryptography;
using System.Windows.Forms;
using Chezhi.Licensing;
using Microsoft.Win32;

internal static class CandidateTrust
{
    internal static string Origin;
    internal static byte[] DllHash, Scope, SigningKey, CA;
}

internal static class LicenseUpgradeProbe
{
    private const string SyntheticCard = "ABCDE-FGHJK-MNPQR-STVWX-YZ012";

    private static byte[] DecodeHex(string value)
    {
        var bytes = new byte[value.Length / 2];
        for (int i = 0; i < bytes.Length; i++) bytes[i] = Convert.ToByte(value.Substring(i * 2, 2), 16);
        return bytes;
    }

    internal static bool Verify(string root, bool seedAllowed)
    {
        string server = Path.Combine(root, "licensing-server");
        var config = File.ReadAllLines(Path.Combine(server, "fixture.txt"));
        var issuedCard = Path.Combine(server, "fixture-card.txt");
        var fixtureCard = File.Exists(issuedCard) ? File.ReadAllText(issuedCard).Trim() : SyntheticCard;
        var uri = new Uri(config[0]);
        if (uri.Scheme != "https" || uri.Host != "127.0.0.1") return false;
        CandidateTrust.Origin = config[0];
        CandidateTrust.Scope = DecodeHex(config[1]);
        CandidateTrust.SigningKey = DecodeHex(config[2]);
        CandidateTrust.CA = File.ReadAllBytes(Path.Combine(server, "fixture-ca.cer"));
        CandidateTrust.DllHash = DecodeHex(File.ReadAllText(Path.Combine(root, "sdk-hash.txt")));
        var id = Guid.Parse(File.ReadAllText(Path.Combine(root, "profile-id.txt")));
        var enrollment = DeviceEnrollment.Fixture(id);
        var cardStore = LicenseCardStore.Fixture(id);
        string identityPath = Path.Combine(root, "license-identity.txt");
        string cipherDigestPath = Path.Combine(root, "license-ciphertext-sha256.txt");
        bool seed = !File.Exists(identityPath);
        if (seed && !seedAllowed) return false;
        bool accepted = false;
        using (var owner = new Form { Text = "Isolated license upgrade fixture", ShowInTaskbar = false, Opacity = 0 })
        using (var gate = new DesktopLicenseGate(id)) {
            owner.Shown += async delegate {
                try {
                    if (seed) {
                        gate.FixtureCard = fixtureCard;
                        gate.FixtureRemember = true;
                    }
                    if (!await gate.VerifyAsync(owner, seed) || !gate.Allowed || (!seed && gate.FixtureDialogCount != 0)) return;
                    if (seed) {
                        gate.FixtureRenewDue();
                        if (!await gate.RenewIfDueAsync() || !gate.Allowed) return;
                        Console.WriteLine("CHEZHI_91_STANDARD_USER_ACTIVATE_AND_RENEW_PASS");
                    }
                    using (var key = enrollment.OpenExisting()) {
                        string fp = Convert.ToBase64String(key.Fingerprint);
                        byte[] saved = cardStore.Load(key.Fingerprint, CandidateTrust.Scope);
                        try {
                            if (saved == null || System.Text.Encoding.ASCII.GetString(saved) != fixtureCard) return;
                            string cipherDigest;
                            using (var registry = Registry.CurrentUser.OpenSubKey(cardStore.FixturePath))
                            using (var sha = SHA256.Create()) {
                                var encrypted = registry == null ? null : registry.GetValue("Card") as byte[];
                                if (encrypted == null) return;
                                cipherDigest = Convert.ToBase64String(sha.ComputeHash(encrypted));
                            }
                            if (seed) {
                                File.WriteAllText(cipherDigestPath, cipherDigest);
                                File.WriteAllText(identityPath, fp);
                            }
                            accepted = File.ReadAllText(identityPath) == fp &&
                                File.ReadAllText(cipherDigestPath) == cipherDigest;
                        } finally {
                            if (saved != null) Array.Clear(saved, 0, saved.Length);
                        }
                    }
                } catch (Exception ex) { Console.Error.WriteLine(ex.GetType().Name); }
                finally { owner.Close(); }
            };
            Application.Run(owner);
        }
        return accepted;
    }
}
#endif
