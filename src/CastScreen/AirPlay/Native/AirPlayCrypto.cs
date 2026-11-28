using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto.Agreement;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;

namespace CastScreen.AirPlay.Native;

/// <summary>本机的 AirPlay 身份：Ed25519 长期密钥（公钥会出现在 mDNS 的 pk 字段里）。</summary>
public sealed class AirPlayIdentity
{
    private readonly Ed25519PrivateKeyParameters _private;
    public byte[] PublicKey { get; }

    public AirPlayIdentity(byte[] seed32)
    {
        _private = new Ed25519PrivateKeyParameters(seed32, 0);
        PublicKey = _private.GeneratePublicKey().GetEncoded();
    }

    public byte[] Sign(byte[] message)
    {
        var signer = new Ed25519Signer();
        signer.Init(true, _private);
        signer.BlockUpdate(message, 0, message.Length);
        return signer.GenerateSignature();
    }

    public static bool Verify(byte[] publicKey, byte[] message, byte[] signature)
    {
        try
        {
            var signer = new Ed25519Signer();
            signer.Init(false, new Ed25519PublicKeyParameters(publicKey, 0));
            signer.BlockUpdate(message, 0, message.Length);
            return signer.VerifySignature(signature);
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>
/// 传统配对（legacy pair-verify）：
/// 1) 客户端发来 X25519 公钥 + Ed25519 公钥；我们生成临时 X25519 密钥对，算出共享密钥，
///    用 Ed25519 对 (我方X25519公钥 || 对方X25519公钥) 签名，签名用 AES-CTR 加密后返回。
/// 2) 客户端发来它的加密签名，我们用同一 CTR 流（跳过前 64 字节）解密并验证。
/// </summary>
public sealed class PairVerify
{
    private byte[]? _theirEcdh;
    private byte[]? _theirEd;
    private byte[]? _ourEcdh;

    public byte[]? SharedSecret { get; private set; }
    public bool Verified { get; private set; }

    public byte[] Step1(AirPlayIdentity identity, byte[] theirEcdh, byte[] theirEd)
    {
        _theirEcdh = theirEcdh;
        _theirEd = theirEd;

        var priv = new X25519PrivateKeyParameters(new SecureRandom());
        _ourEcdh = priv.GeneratePublicKey().GetEncoded();
        var agreement = new X25519Agreement();
        agreement.Init(priv);
        var shared = new byte[32];
        agreement.CalculateAgreement(new X25519PublicKeyParameters(theirEcdh, 0), shared, 0);
        SharedSecret = shared;

        var signature = identity.Sign([.. _ourEcdh, .. theirEcdh]);
        var encrypted = CreateCipher(shared).Transform(signature);
        return [.. _ourEcdh, .. encrypted];
    }

    public bool Step2(byte[] encryptedSignature)
    {
        if (SharedSecret == null || _ourEcdh == null || _theirEcdh == null || _theirEd == null) return false;
        var ctr = CreateCipher(SharedSecret);
        ctr.Transform(new byte[64]); // 跳过我方签名用掉的 64 字节密钥流
        var signature = ctr.Transform(encryptedSignature);
        Verified = AirPlayIdentity.Verify(_theirEd, [.. _theirEcdh, .. _ourEcdh], signature);
        return Verified;
    }

    private static AesCtr CreateCipher(byte[] shared)
    {
        var key = Sha512Prefix(Encoding.ASCII.GetBytes("Pair-Verify-AES-Key"), shared);
        var iv = Sha512Prefix(Encoding.ASCII.GetBytes("Pair-Verify-AES-IV"), shared);
        return new AesCtr(key, iv);
    }

    public static byte[] Sha512Prefix(byte[] a, byte[] b) => SHA512.HashData([.. a, .. b])[..16];
}

/// <summary>连续的 AES-128-CTR 流（跨数据包保持密钥流位置）。</summary>
public sealed class AesCtr : IDisposable
{
    private readonly Aes _aes;
    private readonly byte[] _counter;
    private readonly byte[] _keystream = new byte[16];
    private int _used = 16;

    public AesCtr(byte[] key, byte[] iv)
    {
        _aes = Aes.Create();
        _aes.Key = key;
        _counter = (byte[])iv.Clone();
    }

    public byte[] Transform(byte[] data)
    {
        var copy = (byte[])data.Clone();
        TransformInPlace(copy);
        return copy;
    }

    public void TransformInPlace(Span<byte> data)
    {
        for (int i = 0; i < data.Length; i++)
        {
            if (_used == 16)
            {
                _aes.EncryptEcb(_counter, _keystream, PaddingMode.None);
                for (int j = 15; j >= 0; j--) if (++_counter[j] != 0) break; // 128 位大端计数器加一
                _used = 0;
            }
            data[i] ^= _keystream[_used++];
        }
    }

    public void Dispose() => _aes.Dispose();
}

/// <summary>会话密钥派生。</summary>
public static class AirPlayKeys
{
    /// <summary>SETUP 里的 ekey 经 FairPlay 解出后，再与配对共享密钥做 SHA-512，取前 16 字节。</summary>
    public static byte[] SessionAesKey(byte[] fairPlayKey, byte[]? ecdhShared) =>
        ecdhShared == null ? fairPlayKey : PairVerify.Sha512Prefix(fairPlayKey, ecdhShared);

    /// <summary>镜像视频流的 AES-CTR 密钥和 IV（与 streamConnectionID 绑定）。</summary>
    public static (byte[] Key, byte[] Iv) MirrorKeys(byte[] sessionAesKey, ulong streamConnectionId)
    {
        var key = PairVerify.Sha512Prefix(Encoding.ASCII.GetBytes($"AirPlayStreamKey{streamConnectionId}"), sessionAesKey);
        var iv = PairVerify.Sha512Prefix(Encoding.ASCII.GetBytes($"AirPlayStreamIV{streamConnectionId}"), sessionAesKey);
        return (key, iv);
    }
}

/// <summary>音频包解密：AES-128-CBC，每个包从 eiv 重新开始，只解密完整的 16 字节块，剩余字节是明文。</summary>
public sealed class AudioDecryptor : IDisposable
{
    private readonly Aes _aes;
    private readonly byte[] _iv;

    public AudioDecryptor(byte[] key, byte[] iv)
    {
        _aes = Aes.Create();
        _aes.Key = key;
        _iv = iv;
    }

    public byte[] Decrypt(ReadOnlySpan<byte> payload)
    {
        var output = payload.ToArray();
        int encLen = payload.Length / 16 * 16;
        if (encLen > 0) _aes.DecryptCbc(payload[..encLen], _iv, output.AsSpan(0, encLen), PaddingMode.None);
        return output;
    }

    public void Dispose() => _aes.Dispose();
}
