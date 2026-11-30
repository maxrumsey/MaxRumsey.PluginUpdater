using System.IO;
using System.Text;
using MaxRumsey.PluginUpdater.Integrity;
using Xunit;

namespace MaxRumsey.PluginUpdater.Tests
{
    public class ManifestVerifierTests
    {
        private static IntegrityFailure Fails(string dir, System.Security.Cryptography.ECDsa key, string name = "GUI", long min = -1) =>
            Assert.Throws<IntegrityException>(() => ManifestVerifier.Verify(dir, PublicKey.Import(PublicKey.Export(key)), name, min)).Failure;

        [Fact]
        public void Valid_release_verifies_through_exported_public_key()
        {
            using var tmp = new TempDir();
            using var key = Release.NewKey();
            Release.CreateSigned(tmp.Path, key, version: 5);

            using var pub = PublicKey.Import(PublicKey.Export(key));
            var m = ManifestVerifier.Verify(tmp.Path, pub, "GUI", minimumVersion: 5);

            Assert.Equal(5, m.Version);
            Assert.Equal(3, m.Files.Count);
            Assert.True(m.Files.ContainsKey("assets/icon.dat"));
        }

        [Fact]
        public void Wrong_key_is_rejected()
        {
            using var tmp = new TempDir();
            using var key = Release.NewKey();
            using var other = Release.NewKey();
            Release.CreateSigned(tmp.Path, key);
            Assert.Equal(IntegrityFailure.BadSignature, Fails(tmp.Path, other));
        }

        [Fact]
        public void Edited_manifest_is_rejected()
        {
            using var tmp = new TempDir();
            using var key = Release.NewKey();
            Release.CreateSigned(tmp.Path, key);
            var path = Path.Combine(tmp.Path, Manifest.FileName);
            File.AppendAllText(path, " "); // still valid JSON, but not the signed bytes
            Assert.Equal(IntegrityFailure.BadSignature, Fails(tmp.Path, key));
        }

        [Fact]
        public void Garbage_signature_is_rejected()
        {
            using var tmp = new TempDir();
            using var key = Release.NewKey();
            Release.CreateSigned(tmp.Path, key);
            File.WriteAllText(Path.Combine(tmp.Path, Manifest.SignatureFileName), "not base64!!");
            Assert.Equal(IntegrityFailure.BadSignature, Fails(tmp.Path, key));
        }

        [Fact]
        public void Missing_signature_is_rejected()
        {
            using var tmp = new TempDir();
            using var key = Release.NewKey();
            Release.CreateSigned(tmp.Path, key);
            File.Delete(Path.Combine(tmp.Path, Manifest.SignatureFileName));
            Assert.Equal(IntegrityFailure.MissingManifest, Fails(tmp.Path, key));
        }

        [Fact]
        public void Tampered_file_is_rejected()
        {
            using var tmp = new TempDir();
            using var key = Release.NewKey();
            Release.CreateSigned(tmp.Path, key);
            File.AppendAllText(Path.Combine(tmp.Path, "GUI.dll"), "x");
            Assert.Equal(IntegrityFailure.HashMismatch, Fails(tmp.Path, key));
        }

        [Fact]
        public void Unlisted_file_is_rejected()
        {
            using var tmp = new TempDir();
            using var key = Release.NewKey();
            Release.CreateSigned(tmp.Path, key);
            File.WriteAllText(Path.Combine(tmp.Path, "assets", "evil.dll"), "x");
            Assert.Equal(IntegrityFailure.UnlistedFile, Fails(tmp.Path, key));
        }

        [Fact]
        public void Missing_file_is_rejected()
        {
            using var tmp = new TempDir();
            using var key = Release.NewKey();
            Release.CreateSigned(tmp.Path, key);
            File.Delete(Path.Combine(tmp.Path, "GUI.Shared.dll"));
            Assert.Equal(IntegrityFailure.MissingFile, Fails(tmp.Path, key));
        }

        [Fact]
        public void Name_mismatch_is_rejected()
        {
            using var tmp = new TempDir();
            using var key = Release.NewKey();
            Release.CreateSigned(tmp.Path, key, name: "OtherPlugin");
            Assert.Equal(IntegrityFailure.NameMismatch, Fails(tmp.Path, key, name: "GUI"));
        }

        [Fact]
        public void Lower_version_than_floor_is_rejected_equal_is_allowed()
        {
            using var tmp = new TempDir();
            using var key = Release.NewKey();
            Release.CreateSigned(tmp.Path, key, version: 4);
            Assert.Equal(IntegrityFailure.Rollback, Fails(tmp.Path, key, min: 5));

            using var pub = PublicKey.Import(PublicKey.Export(key));
            ManifestVerifier.Verify(tmp.Path, pub, "GUI", minimumVersion: 4);
        }

        [Fact]
        public void Signed_manifest_with_path_traversal_is_rejected()
        {
            using var tmp = new TempDir();
            using var key = Release.NewKey();
            var json = Encoding.UTF8.GetBytes(
                "{\"name\":\"GUI\",\"version\":1,\"files\":{\"..\\/evil.dll\":\"" + new string('a', 64) + "\"}}");
            File.WriteAllBytes(Path.Combine(tmp.Path, Manifest.FileName), json);
            File.WriteAllText(Path.Combine(tmp.Path, Manifest.SignatureFileName), ManifestVerifier.Sign(json, key));
            Assert.Equal(IntegrityFailure.MalformedManifest, Fails(tmp.Path, key));
        }

        [Theory]
        [InlineData("")]
        [InlineData("AAAA")]
        [InlineData("not base64")]
        public void Bad_public_keys_are_rejected(string pub) =>
            Assert.Equal(IntegrityFailure.BadPublicKey, Assert.Throws<IntegrityException>(() => PublicKey.Import(pub)).Failure);

        [Fact]
        public void Point_not_on_curve_is_rejected()
        {
            var raw = new byte[64];
            raw[31] = 1; raw[63] = 1;
            Assert.Equal(IntegrityFailure.BadPublicKey,
                Assert.Throws<IntegrityException>(() => PublicKey.Import(System.Convert.ToBase64String(raw))).Failure);
        }
    }
}
