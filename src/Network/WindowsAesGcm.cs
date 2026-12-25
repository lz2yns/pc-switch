using System.Security.Cryptography;
using Org.BouncyCastle.Tls;
using Org.BouncyCastle.Tls.Crypto;
using Org.BouncyCastle.Tls.Crypto.Impl;
using Org.BouncyCastle.Tls.Crypto.Impl.BC;

namespace PcSwitch.Network;

/// <summary>
/// BouncyCastle gère tout le protocole TLS 1.3 ; seul le calcul AES-GCM est confié à Windows (via .NET),
/// qui utilise les instructions AES du processeur. C'est le même algorithme standard, en beaucoup plus rapide,
/// ce qui compte sur un vieux PC.
/// </summary>
internal sealed class WindowsAesTlsCrypto : BcTlsCrypto
{
    protected override TlsAeadCipher CreateCipher_Aes_Gcm(TlsCryptoParameters cryptoParams, int cipherKeySize, int macSize) =>
        AesGcm.IsSupported
            ? new TlsAeadCipher(cryptoParams, new Engine(true), new Engine(false), cipherKeySize, macSize, TlsAeadCipher.AEAD_GCM)
            : base.CreateCipher_Aes_Gcm(cryptoParams, cipherKeySize, macSize);

    private sealed class Engine(bool encrypting) : TlsAeadCipherImpl
    {
        private const int TagSize = 16;
        private readonly byte[] _nonce = new byte[12];
        private byte[] _associated = [];
        private AesGcm? _aes;

        public void SetKey(byte[] key, int keyOff, int keyLen) => SetKey(key.AsSpan(keyOff, keyLen));

        public void SetKey(ReadOnlySpan<byte> key)
        {
            _aes?.Dispose();
            _aes = new AesGcm(key, TagSize);
        }

        public void Init(byte[] nonce, int macSize, byte[] additionalData) => Init(nonce.AsSpan(), macSize, additionalData);

        public void Init(ReadOnlySpan<byte> nonce, int macSize, ReadOnlySpan<byte> additionalData)
        {
            if (nonce.Length != _nonce.Length || macSize != TagSize) throw new TlsFatalAlert(AlertDescription.internal_error);
            nonce.CopyTo(_nonce);
            _associated = additionalData.ToArray();
        }

        public int GetOutputSize(int inputLength) => encrypting ? inputLength + TagSize : Math.Max(0, inputLength - TagSize);

        public int DoFinal(byte[] input, int inputOffset, int inputLength, byte[] output, int outputOffset) =>
            Run(_associated, input.AsSpan(inputOffset, inputLength), output.AsSpan(outputOffset));

        public int DoFinal(byte[] additionalData, byte[] input, int inputOffset, int inputLength, byte[] output, int outputOffset) =>
            Run(additionalData is { Length: > 0 } ? [.. _associated, .. additionalData] : _associated, input.AsSpan(inputOffset, inputLength), output.AsSpan(outputOffset));

        private int Run(ReadOnlySpan<byte> associated, ReadOnlySpan<byte> input, Span<byte> output)
        {
            var aes = _aes ?? throw new TlsFatalAlert(AlertDescription.internal_error);
            if (encrypting)
            {
                aes.Encrypt(_nonce, input, output[..input.Length], output.Slice(input.Length, TagSize), associated);
                return input.Length + TagSize;
            }
            int size = input.Length - TagSize;
            if (size < 0) throw new TlsFatalAlert(AlertDescription.decode_error);
            try
            {
                aes.Decrypt(_nonce, input[..size], input.Slice(size, TagSize), output[..size], associated);
            }
            catch (AuthenticationTagMismatchException e)
            {
                // Données modifiées en route : la connexion est rompue, rien n'est livré.
                throw new TlsFatalAlert(AlertDescription.bad_record_mac, e);
            }
            return size;
        }

        public void Reset() { }
    }
}
