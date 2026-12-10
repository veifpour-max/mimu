using System.Security.Cryptography;
using LocalMimu.Models;
using Xunit;

namespace MimuClient.Tests;

public class CryptoEngineTests
{
    [Fact]
    public void EncryptDecrypt_RoundTrips_PlainText()
    {
        using var alice = new CryptoEngine();
        using var bob = new CryptoEngine();

        var aliceSecret = alice.GetSharedSecret(bob.GetMyPublicKeyBase64());
        var bobSecret = bob.GetSharedSecret(alice.GetMyPublicKeyBase64());

        const string message = "Секретное сообщение которое сервер не должен видеть";

        var encrypted = alice.Encrypt(message, aliceSecret);
        var decrypted = bob.Decrypt(encrypted, bobSecret);

        Assert.Equal(message, decrypted);
        Assert.DoesNotContain("Секретное", encrypted.ChiperTextBase64);
    }

    [Fact]
    public void SharedSecrets_AreDirectional_ForXWing()
    {
        using var alice = new CryptoEngine();
        using var bob = new CryptoEngine();

        var aliceSecret = alice.GetSharedSecret(bob.GetMyPublicKeyBase64());
        var bobSecret = bob.GetSharedSecret(alice.GetMyPublicKeyBase64());

        Assert.Equal(1152, aliceSecret.Length);
        Assert.NotEqual(Convert.ToBase64String(aliceSecret), Convert.ToBase64String(bobSecret));

        const string message = "Секретное сообщение которое сервер не должен видеть";
        var encrypted = alice.Encrypt(message, aliceSecret);
        Assert.Equal(message, bob.Decrypt(encrypted, bobSecret));
    }

    [Fact]
    public void XWingSelfCopy_AllowsSenderToReadOwnHistory()
    {
        using var alice = new CryptoEngine();
        using var bob = new CryptoEngine();

        var peerSecret = alice.GetSharedSecret(bob.GetMyPublicKeyBase64());
        var peerPayload = alice.Encrypt("sent message", peerSecret);
        Assert.ThrowsAny<CryptographicException>(() => alice.Decrypt(peerPayload, Array.Empty<byte>()));

        var selfSecret = alice.GetSharedSecret(alice.GetMyPublicKeyBase64());
        var selfPayload = alice.Encrypt("sent message", selfSecret);
        Assert.Equal("sent message", alice.Decrypt(selfPayload, Array.Empty<byte>()));

        var packedPrivateKey = alice.ExportMyPrivateKey();
        using var restoredAlice = new CryptoEngine();
        restoredAlice.LoadMyPrivateKey(packedPrivateKey);
        Assert.Equal("sent message", restoredAlice.Decrypt(selfPayload, Array.Empty<byte>()));
    }

    [Fact]
    public void EncryptBytes_DecryptBytesToBytes_RoundTrips()
    {
        using var alice = new CryptoEngine();
        using var bob = new CryptoEngine();

        var secret = alice.GetSharedSecret(bob.GetMyPublicKeyBase64());
        var shared = bob.GetSharedSecret(alice.GetMyPublicKeyBase64());

        var plainBytes = new byte[] { 1, 2, 3, 4, 5, 250 };
        var encrypted = alice.EncryptBytes(plainBytes, secret);
        var decrypted = bob.DecryptBytesToBytes(encrypted, shared);

        Assert.Equal(plainBytes, decrypted);
    }

    [Fact]
    public void PrivateKey_ExportImport_RoundTrips()
    {
        using var original = new CryptoEngine();
        Assert.False(original.NeedsPublicKeyUpload);
        var exportedPrivate = original.ExportMyPrivateKey();
        var originalPublic = original.GetMyPublicKeyBase64();

        using var restored = new CryptoEngine();
        restored.LoadMyPrivateKey(exportedPrivate);
        var restoredPublic = restored.GetMyPublicKeyBase64();

        Assert.Equal(originalPublic, restoredPublic);
        Assert.False(restored.NeedsPublicKeyUpload);
        Assert.Equal(1216, Convert.FromBase64String(restoredPublic).Length);
    }

    [Fact]
    public void LegacyPrivateKey_IsMigrated_ToXWing_AndKeepsLegacyDecryption()
    {
        using var legacy = ECDiffieHellman.Create(ECCurve.NamedCurves.brainpoolP256r1);
        using var sender = ECDiffieHellman.Create(ECCurve.NamedCurves.brainpoolP256r1);
        byte[] legacyPrivateKey = legacy.ExportECPrivateKey();

        byte[] rawSecret = sender.DeriveKeyMaterial(legacy.PublicKey);
        byte[] legacySecret = HKDF.DeriveKey(HashAlgorithmName.SHA256, rawSecret, 32, null, null);
        string senderPublicKey = Convert.ToBase64String(sender.PublicKey.ExportSubjectPublicKeyInfo());

        using var encryptor = new CryptoEngine();
        var encrypted = encryptor.Encrypt("legacy payload", legacySecret);

        using var migrated = new CryptoEngine();
        migrated.LoadMyPrivateKey(legacyPrivateKey);

        Assert.True(migrated.NeedsPublicKeyUpload);
        Assert.Equal(1216, Convert.FromBase64String(migrated.GetMyPublicKeyBase64()).Length);
        Assert.Equal(legacySecret, migrated.GetSharedSecret(senderPublicKey));
        Assert.Equal("legacy payload", migrated.Decrypt(encrypted, legacySecret));

        byte[] pendingBlob = migrated.ExportMyPrivateKey();
        Assert.Equal(0x03, pendingBlob[4]);

        migrated.MarkPublicKeyUploaded();
        Assert.False(migrated.NeedsPublicKeyUpload);
        byte[] uploadedBlob = migrated.ExportMyPrivateKey();
        Assert.Equal(0x01, uploadedBlob[4]);

        using var restored = new CryptoEngine();
        restored.LoadMyPrivateKey(uploadedBlob);
        Assert.False(restored.NeedsPublicKeyUpload);
        Assert.Equal(migrated.GetMyPublicKeyBase64(), restored.GetMyPublicKeyBase64());
        Assert.Equal("legacy payload", restored.Decrypt(encrypted, legacySecret));
    }
}
