using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using NUnit.Framework;

namespace DmytroUdovychenko.Tracking.Tests
{
    public class EncryptingEventStoreTests
    {
        private const string KEY_A = "correct-horse-battery-staple";
        private const string KEY_B = "a-completely-different-key";

        private sealed class RecordingLogger : ITrackingLogger
        {
            public readonly List<string> Messages = new List<string>();
            public readonly List<Exception> Exceptions = new List<Exception>();

            public void Log(TrackingLogLevel level, string message, Exception exception = null)
            {
                Messages.Add(message);
                Exceptions.Add(exception);
            }
        }

        private sealed class ThrowingRawEventStore : IRawEventStore
        {
            private readonly Exception m_failure;

            public ThrowingRawEventStore(Exception failure)
            {
                m_failure = failure;
            }

            public void Save(IReadOnlyList<TrackingEvent> events) => throw m_failure;

            public IReadOnlyList<TrackingEvent> Load() => Array.Empty<TrackingEvent>();

            public void Clear() => throw m_failure;

            public void SaveRaw(string serializedPayload) => throw m_failure;

            public bool TryLoadRaw(out string serializedPayload)
            {
                serializedPayload = null;
                return false;
            }
        }

        private static string EncryptPlaintext(EncryptingEventStore store, string plaintext)
        {
            MethodInfo encrypt = typeof(EncryptingEventStore).GetMethod(
                "Encrypt", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.IsNotNull(encrypt);
            return (string)encrypt.Invoke(store, new object[] { plaintext });
        }

        [Test]
        public void Save_Load_RoundTrips()
        {
            InMemoryRawEventStore inner = new InMemoryRawEventStore();
            EncryptingEventStore store = new EncryptingEventStore(inner, KEY_A);
            TrackingEvent original = new TrackingEvent(
                id: "id-1",
                type: TrackingEventType.EVENT,
                name: "roundtrip_event",
                timestampUtc: TestEvents.T0,
                sessionId: "sess",
                userId: "user-9",
                sdkVersion: TrackingSdk.VERSION,
                platform: TestConstants.TEST_PLATFORM,
                appVersion: TestConstants.TEST_APP_VERSION,
                deviceModel: TestConstants.TEST_DEVICE_MODEL,
                osVersion: TestConstants.TEST_OS_VERSION,
                networkType: TestConstants.TEST_NETWORK_TYPE,
                timezone: TestConstants.TEST_TIMEZONE,
                locale: TestConstants.TEST_LOCALE,
                bundleId: TestConstants.TEST_BUNDLE_ID,
                payload: new Dictionary<string, object>
                {
                    ["name"] = "purchase",
                    ["count"] = 42,
                    ["ratio"] = 0.5,
                    ["flag"] = true,
                });

            store.Save(new[] { original });
            IReadOnlyList<TrackingEvent> loaded = store.Load();

            Assert.AreEqual(1, loaded.Count);
            TrackingEvent e = loaded[0];
            Assert.AreEqual(original.Id, e.Id);
            Assert.AreEqual(original.Type, e.Type);
            Assert.AreEqual(original.TimestampUtc, e.TimestampUtc);
            Assert.AreEqual(original.SessionId, e.SessionId);
            Assert.AreEqual(original.UserId, e.UserId);
            Assert.AreEqual(original.SdkVersion, e.SdkVersion);
            Assert.AreEqual(original.Platform, e.Platform);
            Assert.AreEqual(original.AppVersion, e.AppVersion);
            Assert.AreEqual(original.DeviceModel, e.DeviceModel);
            Assert.AreEqual(original.OsVersion, e.OsVersion);
            Assert.AreEqual(original.NetworkType, e.NetworkType);
            Assert.AreEqual(original.Timezone, e.Timezone);
            Assert.AreEqual(original.Locale, e.Locale);
            Assert.AreEqual(original.BundleId, e.BundleId);
            Assert.AreEqual("purchase", e.Payload["name"]);
            Assert.AreEqual(42, e.Payload["count"]);
            Assert.AreEqual(0.5, e.Payload["ratio"]);
            Assert.AreEqual(true, e.Payload["flag"]);
        }

        [Test]
        public void Load_WrongKey_ReturnsEmptyNeverThrows()
        {
            InMemoryRawEventStore inner = new InMemoryRawEventStore();
            EncryptingEventStore writer = new EncryptingEventStore(inner, KEY_A);
            writer.Save(new[] { TestEvents.Message("a") });

            EncryptingEventStore reader = new EncryptingEventStore(inner, KEY_B);
            IReadOnlyList<TrackingEvent> loaded = null;

            Assert.DoesNotThrow(() => loaded = reader.Load());
            Assert.AreEqual(0, loaded.Count);
        }

        [Test]
        public void Load_CorruptCiphertext_ReturnsEmptyNeverThrows()
        {
            InMemoryRawEventStore inner = new InMemoryRawEventStore();
            inner.SaveRaw("not valid ciphertext at all");
            EncryptingEventStore store = new EncryptingEventStore(inner, KEY_A);

            IReadOnlyList<TrackingEvent> loaded = null;
            Assert.DoesNotThrow(() => loaded = store.Load());
            Assert.AreEqual(0, loaded.Count);
        }

        [Test]
        public void Load_NoBacklog_ReturnsEmpty()
        {
            InMemoryRawEventStore inner = new InMemoryRawEventStore();
            EncryptingEventStore store = new EncryptingEventStore(inner, KEY_A);

            Assert.AreEqual(0, store.Load().Count);
        }

        [Test]
        public void Save_ProducesCiphertextNotPlaintext()
        {
            const string marker = "very_unique_plaintext_marker_xyz";
            InMemoryRawEventStore inner = new InMemoryRawEventStore();
            EncryptingEventStore store = new EncryptingEventStore(inner, KEY_A);

            store.Save(new[] { TestEvents.Message(marker) });

            StringAssert.DoesNotContain(marker, inner.RawPayload);
        }

        [Test]
        public void Save_WhenInnerStoreFails_LogsAndRethrowsSameFailure()
        {
            IOException failure = new IOException("inner save failed");
            ThrowingRawEventStore inner = new ThrowingRawEventStore(failure);
            RecordingLogger logger = new RecordingLogger();
            EncryptingEventStore store = new EncryptingEventStore(inner, KEY_A, logger);

            IOException thrown = Assert.Throws<IOException>(
                () => store.Save(new[] { TestEvents.Message("cannot-write") }));

            Assert.AreSame(failure, thrown);
            Assert.IsTrue(
                logger.Messages.Exists(message => message.Contains("EncryptingEventStore.Save failed")),
                "the inner write failure must be diagnosed before it is propagated");
            CollectionAssert.Contains(logger.Exceptions, failure);
        }

        [Test]
        public void Load_PlaintextPreEncryptionBacklog_MigratesInsteadOfDiscarding()
        {
            // An app update that enables EncryptionKey must not lose the backlog persisted before it.
            InMemoryRawEventStore inner = new InMemoryRawEventStore();
            inner.SaveRaw(EventSerializer.ToJson(new[] { TestEvents.Message("pre-encryption") }));
            EncryptingEventStore store = new EncryptingEventStore(inner, KEY_A);

            IReadOnlyList<TrackingEvent> loaded = store.Load();

            Assert.AreEqual(1, loaded.Count, "the plaintext backlog is migrated, not treated as corrupt");
            Assert.AreEqual("pre-encryption", loaded[0].Payload["message"]);

            store.Save(loaded);
            StringAssert.DoesNotContain("pre-encryption", inner.RawPayload, "re-persisted encrypted");
        }

        [Test]
        public void Load_EncryptedUnreadablePlaintext_LogsGenericParseFailure()
        {
            InMemoryRawEventStore inner = new InMemoryRawEventStore();
            RecordingLogger logger = new RecordingLogger();
            EncryptingEventStore store = new EncryptingEventStore(inner, KEY_A, logger);
            inner.SaveRaw(EncryptPlaintext(store, "not valid event json"));

            IReadOnlyList<TrackingEvent> loaded = store.Load();

            Assert.AreEqual(0, loaded.Count);
            Assert.IsTrue(
                logger.Messages.Exists(message => message.Contains("decrypted backlog is unreadable")),
                "a valid encrypted frame with unreadable plaintext must not be discarded silently");
        }

        [Test]
        public void Load_EncryptedWrongVersion_LogsVersion_NotGenericParseFailure()
        {
            InMemoryRawEventStore inner = new InMemoryRawEventStore();
            RecordingLogger logger = new RecordingLogger();
            EncryptingEventStore store = new EncryptingEventStore(inner, KEY_A, logger);
            string current = EventSerializer.ToJson(new[] { TestEvents.Message("old-encrypted-format") });
            string versionOne = current.Replace(
                $"\"version\":{EventSerializer.FORMAT_VERSION}", "\"version\":1");
            inner.SaveRaw(EncryptPlaintext(store, versionOne));

            IReadOnlyList<TrackingEvent> loaded = store.Load();

            Assert.AreEqual(0, loaded.Count);
            Assert.IsTrue(
                logger.Messages.Exists(message => message.Contains("backlog envelope version 1")),
                "a decrypted old-version envelope must report its version");
            Assert.IsFalse(
                logger.Messages.Exists(message => message.Contains("decrypted backlog is unreadable")),
                "a known version mismatch is more specific than a generic parse failure");
        }

        [Test]
        public void Load_PlaintextWrongVersion_LogsVersion_NotWrongKey()
        {
            InMemoryRawEventStore inner = new InMemoryRawEventStore();
            string current = EventSerializer.ToJson(new[] { TestEvents.Message("old-format") });
            inner.SaveRaw(current.Replace(
                $"\"version\":{EventSerializer.FORMAT_VERSION}", "\"version\":1"));
            RecordingLogger logger = new RecordingLogger();
            EncryptingEventStore store = new EncryptingEventStore(inner, KEY_A, logger);

            IReadOnlyList<TrackingEvent> loaded = store.Load();

            Assert.AreEqual(0, loaded.Count);
            Assert.IsTrue(
                logger.Messages.Exists(message =>
                    message.Contains("plaintext backlog") && message.Contains("version 1")),
                "a plaintext old-version frame must be classified precisely");
            Assert.IsFalse(
                logger.Messages.Exists(message => message.Contains("wrong key")),
                "an identified plaintext version mismatch is not a key failure");
        }

        [Test]
        public void Clear_DelegatesToInner()
        {
            InMemoryRawEventStore inner = new InMemoryRawEventStore();
            EncryptingEventStore store = new EncryptingEventStore(inner, KEY_A);
            store.Save(new[] { TestEvents.Message("a") });

            store.Clear();

            Assert.IsNull(inner.RawPayload);
            Assert.AreEqual(0, store.Load().Count);
        }

        [Test]
        public void Clear_WhenInnerStoreFails_LogsAndRethrowsSameFailure()
        {
            IOException failure = new IOException("inner clear failed");
            ThrowingRawEventStore inner = new ThrowingRawEventStore(failure);
            RecordingLogger logger = new RecordingLogger();
            EncryptingEventStore store = new EncryptingEventStore(inner, KEY_A, logger);

            IOException thrown = Assert.Throws<IOException>(() => store.Clear());

            Assert.AreSame(failure, thrown);
            Assert.IsTrue(
                logger.Messages.Exists(message => message.Contains("EncryptingEventStore.Clear failed")),
                "the inner clear failure must be diagnosed before it is propagated");
            CollectionAssert.Contains(logger.Exceptions, failure);
        }
    }
}
