using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

namespace DmytroUdovychenko.Tracking
{
    /// <summary>
    /// Decorator that encrypts the persisted event backlog at rest, wrapping an
    /// <see cref="IRawEventStore"/> the same way <see cref="LevelFilteringTrackingLogger"/> wraps an
    /// <see cref="ITrackingLogger"/>.
    /// </summary>
    /// <remarks>
    /// <para>Load stays resilient to missing/corrupt data. Failed writes and clears are logged and
    /// rethrown so an owning tracker can retain its durability retry state.</para>
    /// <para><b>Honest caveat:</b> this is a compliance checkbox, not protection against a determined
    /// attacker. The derivation salts below and the key itself ship inside the same app binary the
    /// backlog file sits next to, so anyone who can extract the binary can extract the key.
    /// It stops casual inspection of the on-disk file (e.g. a support engineer poking around a device
    /// backup); it does not stop a motivated reverse engineer.</para>
    /// <para><b>Wire format</b> (encrypt-then-MAC, AES-256-CBC + HMAC-SHA256):
    /// <c>Base64(IV[16] || ciphertext || HMAC-SHA256[32])</c>. One PBKDF2 run (<see cref="Rfc2898DeriveBytes"/>,
    /// fixed documented salt) derives a master key; the AES and HMAC subkeys are HKDF-expand-style HMACs of
    /// it — see the salt/label constants for why a fixed salt is an acceptable tradeoff here.
    /// </para>
    /// </remarks>
    public sealed class EncryptingEventStore : IEventStore
    {
        // Fixed (not per-install random) salt — a random salt would need its own persisted storage for no
        // real gain given the key already ships in the binary. Rationale: DESIGN.md §12 / class remarks.
        private const string MASTER_KEY_SALT = "DmytroUdovychenko.Tracking.EncryptingEventStore.MasterKey.v1";
        // HKDF-expand-style labels: one PBKDF2 run derives a master key, two cheap HMACs split it into the
        // AES and MAC subkeys (a second full PBKDF2 run would double the fixed startup cost for no gain).
        private const string AES_KEY_LABEL = "DmytroUdovychenko.Tracking.AesKey.v1";
        private const string MAC_KEY_LABEL = "DmytroUdovychenko.Tracking.MacKey.v1";
        private const int PBKDF2_ITERATIONS = 10_000;
        private const int MASTER_KEY_SIZE_BYTES = 32;
        private const int HMAC_SIZE_BYTES = 32;
        private const int IV_SIZE_BYTES = 16;

        private readonly IRawEventStore m_inner;
        private readonly ITrackingLogger m_logger;
        private readonly byte[] m_aesKey;
        private readonly byte[] m_macKey;

        public EncryptingEventStore(IRawEventStore inner, string encryptionKey, ITrackingLogger logger = null)
        {
            m_inner = inner ?? throw new ArgumentNullException(nameof(inner));
            if (string.IsNullOrEmpty(encryptionKey))
            {
                throw new ArgumentException("encryptionKey is required and must be non-empty.", nameof(encryptionKey));
            }
            m_logger = logger ?? NullTrackingLogger.Instance;
            byte[] masterKey = DeriveMasterKey(encryptionKey);
            m_aesKey = ExpandKey(masterKey, AES_KEY_LABEL);
            m_macKey = ExpandKey(masterKey, MAC_KEY_LABEL);
        }

        public void Save(IReadOnlyList<TrackingEvent> events)
        {
            try
            {
                string plaintext = EventSerializer.ToJson(events);
                string ciphertext = Encrypt(plaintext);
                m_inner.SaveRaw(ciphertext);
            }
            catch (Exception e)
            {
                m_logger.Log(TrackingLogLevel.Error, "EncryptingEventStore.Save failed", e);
                throw;
            }
        }

        public IReadOnlyList<TrackingEvent> Load()
        {
            try
            {
                if (!m_inner.TryLoadRaw(out string ciphertext) || string.IsNullOrEmpty(ciphertext))
                {
                    return Array.Empty<TrackingEvent>();
                }

                string plaintext = Decrypt(ciphertext);
                if (plaintext == null)
                {
                    return LoadUndecryptable(ciphertext);
                }

                EventSerializer.ReadResult result = EventSerializer.Read(plaintext);
                if (result.SkippedInvalidCount > 0)
                {
                    m_logger.Log(TrackingLogLevel.Warning,
                        $"EncryptingEventStore.Load: skipped {result.SkippedInvalidCount} malformed persisted event(s).");
                }
                if (!result.Parsed)
                {
                    if (result.RejectedVersion.HasValue)
                    {
                        m_logger.Log(TrackingLogLevel.Warning,
                            $"EncryptingEventStore.Load: backlog envelope version {result.RejectedVersion.Value} is not the expected {EventSerializer.FORMAT_VERSION} — ignoring it; those events are lost.");
                    }
                    else
                    {
                        m_logger.Log(TrackingLogLevel.Warning,
                            "EncryptingEventStore.Load: decrypted backlog is unreadable — ignoring it; those events are lost.");
                    }
                }
                return result.Events;
            }
            catch (Exception e)
            {
                // Wrong key / tampered / corrupted ciphertext must never throw — treated exactly like a
                // corrupt file: log and report "no backlog" (the contract TrackingSystem's reload depends on).
                m_logger.Log(TrackingLogLevel.Error, "EncryptingEventStore.Load failed (wrong key or corrupt data)", e);
                return Array.Empty<TrackingEvent>();
            }
        }

        // The persisted payload didn't decrypt. Distinguish a plaintext pre-encryption backlog (migrate it —
        // enabling the key on an update must not discard durable events) from wrong-key/corrupt data (logged).
        private IReadOnlyList<TrackingEvent> LoadUndecryptable(string raw)
        {
            EventSerializer.ReadResult plaintextResult = EventSerializer.Read(raw);
            if (plaintextResult.Parsed)
            {
                if (plaintextResult.SkippedInvalidCount > 0)
                {
                    m_logger.Log(TrackingLogLevel.Warning,
                        $"EncryptingEventStore.Load: skipped {plaintextResult.SkippedInvalidCount} malformed persisted event(s) in the plaintext backlog.");
                }
                if (plaintextResult.Events.Count > 0)
                {
                    m_logger.Log(TrackingLogLevel.Warning,
                        $"EncryptingEventStore.Load: found a plaintext (pre-encryption) backlog of {plaintextResult.Events.Count} event(s) — loaded; it is re-persisted encrypted from now on.");
                }
                return plaintextResult.Events;
            }
            if (plaintextResult.RejectedVersion.HasValue)
            {
                m_logger.Log(TrackingLogLevel.Warning,
                    $"EncryptingEventStore.Load: found a plaintext backlog with envelope version {plaintextResult.RejectedVersion.Value}, expected {EventSerializer.FORMAT_VERSION} — ignoring it; those events are lost.");
                return Array.Empty<TrackingEvent>();
            }
            m_logger.Log(TrackingLogLevel.Warning,
                "EncryptingEventStore.Load: persisted backlog could not be decrypted (wrong key or corrupt data) — treating as empty; those events are lost.");
            return Array.Empty<TrackingEvent>();
        }

        public void Clear()
        {
            try
            {
                m_inner.Clear();
            }
            catch (Exception e)
            {
                m_logger.Log(TrackingLogLevel.Error, "EncryptingEventStore.Clear failed", e);
                throw;
            }
        }

        private string Encrypt(string plaintext)
        {
            byte[] plaintextBytes = Encoding.UTF8.GetBytes(plaintext ?? string.Empty);
            using (Aes aes = Aes.Create())
            {
                aes.Key = m_aesKey;
                aes.GenerateIV();
                byte[] iv = aes.IV;

                byte[] cipherBytes;
                using (ICryptoTransform encryptor = aes.CreateEncryptor())
                {
                    cipherBytes = encryptor.TransformFinalBlock(plaintextBytes, 0, plaintextBytes.Length);
                }

                byte[] payload = new byte[IV_SIZE_BYTES + cipherBytes.Length];
                Buffer.BlockCopy(iv, 0, payload, 0, IV_SIZE_BYTES);
                Buffer.BlockCopy(cipherBytes, 0, payload, IV_SIZE_BYTES, cipherBytes.Length);

                byte[] mac = ComputeHmac(payload);
                byte[] framed = new byte[payload.Length + HMAC_SIZE_BYTES];
                Buffer.BlockCopy(payload, 0, framed, 0, payload.Length);
                Buffer.BlockCopy(mac, 0, framed, payload.Length, HMAC_SIZE_BYTES);

                return Convert.ToBase64String(framed);
            }
        }

        // Returns null (not throw) when the frame is malformed or the HMAC doesn't verify, so callers
        // can treat "wrong key / tampered" uniformly with "corrupt file" without a try/catch per caller.
        private string Decrypt(string encoded)
        {
            byte[] framed;
            try
            {
                framed = Convert.FromBase64String(encoded);
            }
            catch (FormatException)
            {
                return null;
            }

            if (framed.Length < IV_SIZE_BYTES + HMAC_SIZE_BYTES) return null;

            int payloadLength = framed.Length - HMAC_SIZE_BYTES;
            byte[] payload = new byte[payloadLength];
            Buffer.BlockCopy(framed, 0, payload, 0, payloadLength);
            byte[] receivedMac = new byte[HMAC_SIZE_BYTES];
            Buffer.BlockCopy(framed, payloadLength, receivedMac, 0, HMAC_SIZE_BYTES);

            byte[] expectedMac = ComputeHmac(payload);
            // Verify the HMAC before touching AES so tamper is rejected fast, without risking a
            // padding-oracle-style exception from decrypting attacker-controlled bytes.
            if (!FixedTimeEquals(expectedMac, receivedMac)) return null;

            byte[] iv = new byte[IV_SIZE_BYTES];
            Buffer.BlockCopy(payload, 0, iv, 0, IV_SIZE_BYTES);
            int cipherLength = payloadLength - IV_SIZE_BYTES;
            byte[] cipherBytes = new byte[cipherLength];
            Buffer.BlockCopy(payload, IV_SIZE_BYTES, cipherBytes, 0, cipherLength);

            using (Aes aes = Aes.Create())
            {
                aes.Key = m_aesKey;
                aes.IV = iv;
                using (ICryptoTransform decryptor = aes.CreateDecryptor())
                {
                    byte[] plaintextBytes = decryptor.TransformFinalBlock(cipherBytes, 0, cipherBytes.Length);
                    return Encoding.UTF8.GetString(plaintextBytes);
                }
            }
        }

        private byte[] ComputeHmac(byte[] data)
        {
            using (HMACSHA256 hmac = new HMACSHA256(m_macKey))
            {
                return hmac.ComputeHash(data);
            }
        }

        // CryptographicOperations.FixedTimeEquals is available under netstandard2.1 (Unity's API
        // compatibility level here), so no manual constant-time fallback is needed.
        private static bool FixedTimeEquals(byte[] a, byte[] b) => CryptographicOperations.FixedTimeEquals(a, b);

        // The (string, byte[], int, HashAlgorithmName) constructor is available under netstandard2.1;
        // the newer Pbkdf2(...) one-shot static method is .NET 6+ only, so it is deliberately not used.
        private static byte[] DeriveMasterKey(string password)
        {
            byte[] saltBytes = Encoding.UTF8.GetBytes(MASTER_KEY_SALT);
            using (Rfc2898DeriveBytes pbkdf2 = new Rfc2898DeriveBytes(password, saltBytes, PBKDF2_ITERATIONS, HashAlgorithmName.SHA256))
            {
                return pbkdf2.GetBytes(MASTER_KEY_SIZE_BYTES);
            }
        }

        // HKDF-expand style: HMAC-SHA256(masterKey, label) yields an independent 32-byte subkey per label.
        private static byte[] ExpandKey(byte[] masterKey, string label)
        {
            using (HMACSHA256 hmac = new HMACSHA256(masterKey))
            {
                return hmac.ComputeHash(Encoding.UTF8.GetBytes(label));
            }
        }
    }
}
