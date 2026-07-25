using System;
using System.Collections.Generic;
using System.IO;
using NUnit.Framework;

namespace DmytroUdovychenko.Tracking.Tests
{
    public class FileEventStoreTests
    {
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

        private string m_path;

        [SetUp]
        public void SetUp()
        {
            m_path = Path.Combine(Path.GetTempPath(), "tracking-test-" + Guid.NewGuid().ToString("N") + ".json");
        }

        [TearDown]
        public void TearDown()
        {
            try { if (File.Exists(m_path)) File.Delete(m_path); } catch { /* ignore */ }
            try { if (File.Exists(m_path + ".tmp")) File.Delete(m_path + ".tmp"); } catch { /* ignore */ }
            try { if (Directory.Exists(m_path)) Directory.Delete(m_path, true); } catch { /* ignore */ }
        }

        [Test]
        public void Save_ThenLoad_RoundTripsEvent_AcrossPayloadTypes()
        {
            FileEventStore store = new FileEventStore(m_path);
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
            Assert.AreEqual("id-1", e.Id);
            Assert.AreEqual(TrackingEventType.EVENT, e.Type);
            Assert.AreEqual(TestEvents.T0, e.TimestampUtc);
            Assert.AreEqual("sess", e.SessionId);
            Assert.AreEqual("user-9", e.UserId);
            Assert.AreEqual(TestConstants.TEST_DEVICE_MODEL, e.DeviceModel, "device model round-trips");
            Assert.AreEqual(TestConstants.TEST_OS_VERSION, e.OsVersion, "os version round-trips");
            Assert.AreEqual(TestConstants.TEST_NETWORK_TYPE, e.NetworkType, "network type round-trips");
            Assert.AreEqual(TestConstants.TEST_TIMEZONE, e.Timezone, "timezone round-trips");
            Assert.AreEqual(TestConstants.TEST_LOCALE, e.Locale, "locale round-trips");
            Assert.AreEqual(TestConstants.TEST_BUNDLE_ID, e.BundleId, "bundle id round-trips");
            Assert.AreEqual("purchase", e.Payload["name"]);
            Assert.AreEqual(42, e.Payload["count"]);
            Assert.AreEqual(0.5, e.Payload["ratio"]);
            Assert.AreEqual(true, e.Payload["flag"]);
        }

        [Test]
        public void SerializedEvent_ContainsNoForbiddenFields()
        {
            // BLI-007 "NOT collected" invariant: no stable device id, advertising id, IP, location, or carrier.
            FileEventStore store = new FileEventStore(m_path);
            store.Save(new[] { TestEvents.Message("x") });

            string json = File.ReadAllText(m_path).ToLowerInvariant();
            foreach (string forbidden in new[]
                     { "deviceid", "advertis", "idfa", "idfv", "androidid", "uniqueidentifier", "latitude", "longitude", "carrier", "\"ip\"" })
            {
                StringAssert.DoesNotContain(forbidden, json, $"forbidden field '{forbidden}' must never be serialized");
            }
        }

        [Test]
        public void Load_MissingFile_ReturnsEmpty()
        {
            FileEventStore store = new FileEventStore(m_path);
            Assert.IsFalse(File.Exists(m_path));
            Assert.AreEqual(0, store.Load().Count);
        }

        [Test]
        public void Load_CorruptFile_ReturnsEmpty_WithoutThrowing()
        {
            File.WriteAllText(m_path, "this is not valid json {{{");
            FileEventStore store = new FileEventStore(m_path);

            Assert.DoesNotThrow(() => { IReadOnlyList<TrackingEvent> _ = store.Load(); });
            Assert.AreEqual(0, store.Load().Count);
        }

        [Test]
        public void Load_EventWithCorruptTimestamp_SkipsThatEvent_KeepsOthers()
        {
            string json = "{\"version\":2,\"events\":[" +
                "{\"id\":\"good\",\"type\":\"event\",\"name\":\"good_event\",\"ts\":1700000000000,\"sessionId\":\"s\",\"userId\":\"u\",\"sdkVersion\":\"1\",\"platform\":\"p\",\"appVersion\":\"1\",\"deviceModel\":\"d\",\"osVersion\":\"o\",\"networkType\":\"n\",\"timezone\":\"t\",\"locale\":\"l\",\"bundleId\":\"b\",\"payload\":[]}," +
                "{\"id\":\"bad-ts\",\"type\":\"event\",\"name\":\"bad_event\",\"ts\":9223372036854775807,\"sessionId\":\"s\",\"userId\":\"u\",\"sdkVersion\":\"1\",\"platform\":\"p\",\"appVersion\":\"1\",\"deviceModel\":\"d\",\"osVersion\":\"o\",\"networkType\":\"n\",\"timezone\":\"t\",\"locale\":\"l\",\"bundleId\":\"b\",\"payload\":[]}" +
                "]}";
            File.WriteAllText(m_path, json);
            RecordingLogger logger = new RecordingLogger();
            FileEventStore store = new FileEventStore(m_path, logger);

            IReadOnlyList<TrackingEvent> loaded = store.Load();

            Assert.AreEqual(1, loaded.Count, "the event with a corrupt ts is skipped, not the whole backlog");
            Assert.AreEqual("good", loaded[0].Id);
            Assert.IsTrue(
                logger.Messages.Exists(message => message.Contains("skipped 1 malformed persisted event")),
                "a per-event persistence loss must be diagnosed");
        }

        [Test]
        public void Save_ThenLoad_RoundTripsNaNAndInfinity_AsNumbers()
        {
            FileEventStore store = new FileEventStore(m_path);
            TrackingEvent original = new TrackingEvent(
                id: "id-special",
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
                    ["nan"] = double.NaN,
                    ["inf"] = double.PositiveInfinity,
                    ["ninf"] = double.NegativeInfinity,
                    ["fnan"] = float.NaN,
                });

            store.Save(new[] { original });
            TrackingEvent e = store.Load()[0];

            Assert.IsTrue(e.Payload["nan"] is double nan && double.IsNaN(nan),
                "NaN must stay a double after reload, not degrade to a string");
            Assert.IsTrue(e.Payload["inf"] is double infinity && double.IsPositiveInfinity(infinity));
            Assert.IsTrue(e.Payload["ninf"] is double negative && double.IsNegativeInfinity(negative));
            Assert.IsTrue(e.Payload["fnan"] is float floatNan && float.IsNaN(floatNan));
        }

        [Test]
        public void Load_RecoversTempSnapshot_WhenMainFileIsMissing()
        {
            FileEventStore writer = new FileEventStore(m_path);
            writer.Save(new[] { TestEvents.Message("recovered") });
            // Simulate a crash between writing the temp snapshot and the first-ever rename to the destination.
            File.Move(m_path, m_path + ".tmp");

            FileEventStore store = new FileEventStore(m_path);
            IReadOnlyList<TrackingEvent> loaded = store.Load();

            Assert.AreEqual(1, loaded.Count, "a complete temp snapshot must be recovered, not ignored");
            Assert.AreEqual("recovered", loaded[0].Payload["message"]);
        }

        [Test]
        public void Load_RecoversTempSnapshot_WhenMainFileIsEmpty()
        {
            FileEventStore writer = new FileEventStore(m_path);
            writer.Save(new[] { TestEvents.Message("recovered") });
            // Simulate a power loss where the rename survived but the data blocks did not (zero-byte file).
            File.Move(m_path, m_path + ".tmp");
            File.WriteAllText(m_path, string.Empty);

            FileEventStore store = new FileEventStore(m_path);
            IReadOnlyList<TrackingEvent> loaded = store.Load();

            Assert.AreEqual(1, loaded.Count, "an empty destination with a complete temp snapshot must recover it");
            Assert.AreEqual("recovered", loaded[0].Payload["message"]);
        }

        [Test]
        public void Clear_RemovesPersistedFile()
        {
            FileEventStore store = new FileEventStore(m_path);
            store.Save(new[] { TestEvents.Message("a") });
            Assert.IsTrue(File.Exists(m_path));

            store.Clear();
            Assert.IsFalse(File.Exists(m_path));
            Assert.AreEqual(0, store.Load().Count);
        }

        [Test]
        public void Clear_AlsoRemovesTempSnapshot_SoPurgedDataCannotResurrect()
        {
            FileEventStore store = new FileEventStore(m_path);
            store.Save(new[] { TestEvents.Message("purged") });
            // A stale temp left by an interrupted save must not survive a purge — Load would recover it.
            File.Copy(m_path, m_path + ".tmp");

            store.Clear();

            Assert.IsFalse(File.Exists(m_path + ".tmp"), "Clear must delete the temp snapshot too");
            Assert.AreEqual(0, store.Load().Count, "no resurrection of deleted data via temp recovery");
        }

        [Test]
        public void SaveRaw_ThenTryLoadRaw_RoundTripsExactPayload()
        {
            FileEventStore store = new FileEventStore(m_path);
            const string payload = "arbitrary-serialized-payload-{not even json}";

            store.SaveRaw(payload);

            Assert.IsTrue(store.TryLoadRaw(out string loaded));
            Assert.AreEqual(payload, loaded);
        }

        [Test]
        public void Save_WhenDestinationIsDirectory_LogsAndRethrowsFailure()
        {
            Directory.CreateDirectory(m_path);
            RecordingLogger logger = new RecordingLogger();
            FileEventStore store = new FileEventStore(m_path, logger);

            Exception failure = Assert.Catch<Exception>(
                () => store.Save(new[] { TestEvents.Message("cannot-write") }));

            Assert.IsNotNull(failure);
            Assert.IsTrue(
                logger.Messages.Exists(message => message.Contains("FileEventStore.Save failed")),
                "the write failure must be diagnosed before it is propagated");
            CollectionAssert.Contains(logger.Exceptions, failure);
        }

        [Test]
        public void Clear_WhenDirectoryWasNeverCreated_SucceedsAsAlreadyClear()
        {
            // Nothing durable was ever written, so the purge must not report a failed erase (which would
            // arm the owner's clear-retry and log an error on a completely normal path).
            string missingDirectoryPath = Path.Combine(
                Path.GetTempPath(), "tracking-test-" + Guid.NewGuid().ToString("N"), "nested", "backlog.json");
            RecordingLogger logger = new RecordingLogger();
            FileEventStore store = new FileEventStore(missingDirectoryPath, logger);

            Assert.DoesNotThrow(() => store.Clear());
            Assert.IsFalse(
                logger.Messages.Exists(message => message.Contains("FileEventStore.Clear failed")),
                "a never-created store has nothing to erase — that is not a clear failure");
        }

        [Test]
        public void Clear_WhenDestinationIsDirectory_LogsAndRethrowsFailure()
        {
            Directory.CreateDirectory(m_path);
            RecordingLogger logger = new RecordingLogger();
            FileEventStore store = new FileEventStore(m_path, logger);

            Exception failure = Assert.Catch<Exception>(() => store.Clear());

            Assert.IsNotNull(failure);
            Assert.IsTrue(
                logger.Messages.Exists(message => message.Contains("FileEventStore.Clear failed")),
                "the clear failure must be diagnosed before it is propagated");
            CollectionAssert.Contains(logger.Exceptions, failure);
        }

        [Test]
        public void TryLoadRaw_MissingFile_ReturnsFalse()
        {
            FileEventStore store = new FileEventStore(m_path);
            Assert.IsFalse(File.Exists(m_path));
            Assert.IsFalse(store.TryLoadRaw(out string loaded));
            Assert.IsNull(loaded);
        }
    }
}
