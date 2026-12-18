using System;
using System.Numerics;
using CHT;

namespace CHT.Conquer
{
    /// <summary>
    /// Blowfish in CFB64 mode, the game server cipher after the key exchange (and with the fixed starting key before it).
    /// Gives the same bytes as OpenSSL's BF_set_key + BF_cfb64_encrypt. Works in place, makes no arrays.
    /// Encrypt and decrypt each keep their own IV and position, so the stream carries on however the bytes are split.
    /// A new key restarts both positions but keeps the IVs. Not thread safe: CHT only decrypts on the receive path and
    /// only encrypts under the connection's SendLock.
    /// </summary>
    public sealed class BlowfishCfb64 : IStreamCipher
    {
        private readonly uint[] _p = new uint[18];
        private readonly uint[] _s = new uint[1024];
        private readonly byte[] _encIv = new byte[8], _decIv = new byte[8];
        private int _encNum, _decNum;

        /// <summary>The encrypt IV. Setting it copies the 8 bytes.</summary>
        public byte[] EncryptIV
        {
            get { return _encIv; }
            set { Buffer.BlockCopy(value, 0, _encIv, 0, 8); }
        }

        /// <summary>The decrypt IV. Setting it copies the 8 bytes.</summary>
        public byte[] DecryptIV
        {
            get { return _decIv; }
            set { Buffer.BlockCopy(value, 0, _decIv, 0, 8); }
        }

        /// <summary>Sets the key (OpenSSL BF_set_key: at most the first 72 bytes are used) and restarts both positions.</summary>
        public void SetKey(byte[] key)
        {
            if (key == null || key.Length == 0)
                throw new ArgumentException("Blowfish key is empty", nameof(key));
            var len = Math.Min(key.Length, 72);
            Array.Copy(InitialP, _p, 18);
            Array.Copy(InitialS, _s, 1024);
            var j = 0;
            for (var i = 0; i < 18; i++)
            {
                uint d = 0;
                for (var k = 0; k < 4; k++)
                {
                    d = (d << 8) | key[j];
                    if (++j >= len) j = 0;
                }
                _p[i] ^= d;
            }
            uint l = 0, r = 0;
            for (var i = 0; i < 18; i += 2)
            {
                EncryptBlock(ref l, ref r);
                _p[i] = l;
                _p[i + 1] = r;
            }
            for (var i = 0; i < 1024; i += 2)
            {
                EncryptBlock(ref l, ref r);
                _s[i] = l;
                _s[i + 1] = r;
            }
            _encNum = _decNum = 0;
        }

        /// <summary>Encrypts one 64-bit block (big endian halves, as OpenSSL).</summary>
        public void EncryptBlock(ref uint left, ref uint right)
        {
            var p = _p;
            var s = _s;
            uint l = left, r = right;
            for (var i = 0; i < 16; i += 2)
            {
                l ^= p[i];
                r ^= ((s[l >> 24] + s[256 + ((l >> 16) & 0xff)]) ^ s[512 + ((l >> 8) & 0xff)]) + s[768 + (l & 0xff)];
                r ^= p[i + 1];
                l ^= ((s[r >> 24] + s[256 + ((r >> 16) & 0xff)]) ^ s[512 + ((r >> 8) & 0xff)]) + s[768 + (r & 0xff)];
            }
            l ^= p[16];
            r ^= p[17];
            left = r;
            right = l;
        }

        private void EncryptIv(byte[] iv)
        {
            uint l = (uint)(iv[0] << 24 | iv[1] << 16 | iv[2] << 8 | iv[3]);
            uint r = (uint)(iv[4] << 24 | iv[5] << 16 | iv[6] << 8 | iv[7]);
            EncryptBlock(ref l, ref r);
            iv[0] = (byte)(l >> 24); iv[1] = (byte)(l >> 16); iv[2] = (byte)(l >> 8); iv[3] = (byte)l;
            iv[4] = (byte)(r >> 24); iv[5] = (byte)(r >> 16); iv[6] = (byte)(r >> 8); iv[7] = (byte)r;
        }

        /// <inheritdoc />
        public void Encrypt(Span<byte> data)
        {
            var iv = _encIv;
            var n = _encNum;
            for (var i = 0; i < data.Length; i++)
            {
                if (n == 0)
                    EncryptIv(iv);
                var c = (byte)(data[i] ^ iv[n]);
                iv[n] = c;
                data[i] = c;
                n = (n + 1) & 7;
            }
            _encNum = n;
        }

        /// <inheritdoc />
        public void Decrypt(Span<byte> data)
        {
            var iv = _decIv;
            var n = _decNum;
            for (var i = 0; i < data.Length; i++)
            {
                if (n == 0)
                    EncryptIv(iv);
                var c = data[i];
                data[i] = (byte)(c ^ iv[n]);
                iv[n] = c;
                n = (n + 1) & 7;
            }
            _decNum = n;
        }

        #region Start values (the hex digits of pi, worked out once at start-up)
        private static readonly uint[] InitialP, InitialS;

        static BlowfishCfb64()
        {
            var words = PiWords(18 + 1024);
            InitialP = new uint[18];
            InitialS = new uint[1024];
            Array.Copy(words, 0, InitialP, 0, 18);
            Array.Copy(words, 18, InitialS, 0, 1024);
            //First and last start values from the Blowfish specification.
            if (InitialP[0] != 0x243F6A88 || InitialP[17] != 0x8979FB1B || InitialS[1023] != 0x3AC372E6)
                throw new InvalidOperationException("Blowfish start tables are wrong");
            //Published Blowfish test vector: key of eight zero bytes, block of zeros.
            var test = new BlowfishCfb64();
            test.SetKey(new byte[8]);
            uint l = 0, r = 0;
            test.EncryptBlock(ref l, ref r);
            if (l != 0x4EF99745 || r != 0x6198DD78)
                throw new InvalidOperationException("Blowfish self test failed");
        }

        //The fraction of pi in 32-bit words, by Machin's formula: pi = 16 atan(1/5) - 4 atan(1/239).
        private static uint[] PiWords(int count)
        {
            var bits = count * 32 + 64;
            var one = BigInteger.One << bits;
            var pi = 16 * ArcTanInverse(5, one) - 4 * ArcTanInverse(239, one);
            var fraction = (pi >> 64) & ((BigInteger.One << (count * 32)) - 1);
            var words = new uint[count];
            for (var i = count - 1; i >= 0; i--)
            {
                words[i] = (uint)(fraction & 0xFFFFFFFF);
                fraction >>= 32;
            }
            return words;
        }

        private static BigInteger ArcTanInverse(int x, BigInteger one)
        {
            BigInteger x2 = x * x, power = one / x, sum = power;
            var sign = -1;
            for (var n = 3; !power.IsZero; n += 2)
            {
                power /= x2;
                sum += sign * (power / n);
                sign = -sign;
            }
            return sum;
        }
        #endregion
    }
}
