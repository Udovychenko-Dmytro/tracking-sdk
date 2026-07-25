using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using NUnit.Framework;

namespace DmytroUdovychenko.Tracking.Tests
{
    /// <summary>
    /// Covers <see cref="PayloadCoercion.TryCoerce"/>: the whitelist matrix, the widening rules, the
    /// size caps, lazy-sequence rejection, and the guarded-<c>ToString</c> failure paths.
    /// </summary>
    public class PayloadCoercionTests
    {
        private static PayloadLimits DefaultLimits() => PayloadLimits.FromConfig(new TrackingConfig());

        private static object Coerce(object value)
        {
            PayloadLimits limits = DefaultLimits();
            Assert.IsTrue(PayloadCoercion.TryCoerce(value, in limits, out object coerced), "expected coercion to succeed");
            return coerced;
        }

        private static void AssertDropped(object value, PayloadLimits limits)
        {
            Assert.IsFalse(PayloadCoercion.TryCoerce(value, in limits, out object coerced), "expected the entry to drop");
            Assert.IsNull(coerced);
        }

        [Test]
        public void String_PassesThroughUnchanged()
        {
            Assert.AreEqual("hello", Coerce("hello"));
        }

        [Test]
        public void Bool_StaysNative()
        {
            Assert.AreEqual(true, Coerce(true));
            Assert.IsInstanceOf<bool>(Coerce(false));
        }

        [Test]
        public void IntAndLong_StayNative()
        {
            Assert.IsInstanceOf<int>(Coerce(42));
            Assert.IsInstanceOf<long>(Coerce(42L));
        }

        [Test]
        public void SmallIntegralTypes_WidenToInt()
        {
            Assert.IsInstanceOf<int>(Coerce((byte)7));
            Assert.IsInstanceOf<int>(Coerce((sbyte)-7));
            Assert.IsInstanceOf<int>(Coerce((short)-300));
            Assert.IsInstanceOf<int>(Coerce((ushort)300));
            Assert.AreEqual(300, Coerce((ushort)300));
        }

        [Test]
        public void UInt_WidensToLong()
        {
            object coerced = Coerce(uint.MaxValue);
            Assert.IsInstanceOf<long>(coerced);
            Assert.AreEqual((long)uint.MaxValue, coerced);
        }

        [Test]
        public void ULong_WithinLongRange_WidensToLong()
        {
            object coerced = Coerce((ulong)123);
            Assert.IsInstanceOf<long>(coerced);
            Assert.AreEqual(123L, coerced);
        }

        [Test]
        public void ULong_AboveLongMax_BecomesInvariantString()
        {
            object coerced = Coerce(ulong.MaxValue);
            Assert.IsInstanceOf<string>(coerced);
            Assert.AreEqual("18446744073709551615", coerced);
        }

        [Test]
        public void FloatAndDouble_StayNative_IncludingNonFinite()
        {
            Assert.IsInstanceOf<float>(Coerce(1.5f));
            Assert.IsInstanceOf<double>(Coerce(1.5d));
            Assert.IsInstanceOf<double>(Coerce(double.NaN));
            Assert.IsInstanceOf<double>(Coerce(double.PositiveInfinity));
        }

        [Test]
        public void Decimal_BecomesInvariantString_NoPrecisionLoss()
        {
            object coerced = Coerce(4.99m);
            Assert.IsInstanceOf<string>(coerced);
            Assert.AreEqual("4.99", coerced, "invariant culture — never 4,99");
        }

        [Test]
        public void Char_BecomesString()
        {
            Assert.AreEqual("x", Coerce('x'));
        }

        [Test]
        public void DateTime_RoundTripsAsInvariantOString()
        {
            DateTime value = new DateTime(2026, 7, 24, 12, 0, 0, DateTimeKind.Utc);
            Assert.AreEqual(value.ToString("O", CultureInfo.InvariantCulture), Coerce(value));
        }

        [Test]
        public void DateTimeOffset_RoundTripsAsInvariantOString()
        {
            DateTimeOffset value = new DateTimeOffset(2026, 7, 24, 12, 0, 0, TimeSpan.Zero);
            Assert.AreEqual(value.ToString("O", CultureInfo.InvariantCulture), Coerce(value));
        }

        [Test]
        public void Enum_BecomesMemberName()
        {
            Assert.AreEqual("DropOldest", Coerce(OverflowPolicy.DropOldest));
        }

        [Test]
        public void MaterializedMap_BecomesJsonString()
        {
            Dictionary<string, object> nested = new Dictionary<string, object> { ["a"] = 1 };
            object coerced = Coerce(nested);
            Assert.IsInstanceOf<string>(coerced);
            Assert.AreEqual("{\"a\":1}", coerced);
        }

        [Test]
        public void MaterializedList_BecomesJsonString()
        {
            object coerced = Coerce(new List<object> { 1, 2, 3 });
            Assert.AreEqual("[1,2,3]", coerced);
        }

        [Test]
        public void MaterializedArray_BecomesJsonString()
        {
            object coerced = Coerce(new[] { "a", "b" });
            Assert.AreEqual("[\"a\",\"b\"]", coerced);
        }

        [Test]
        public void LazyEnumerable_IsRejected()
        {
            AssertDropped(LazySequence(), DefaultLimits());
            AssertDropped(Enumerable.Range(0, 3).Select(x => (object)x), DefaultLimits());
        }

        [Test]
        public void NullValue_IsDropped()
        {
            AssertDropped(null, DefaultLimits());
        }

        [Test]
        public void ThrowingToString_IsDropped()
        {
            AssertDropped(new ThrowingToString(), DefaultLimits());
        }

        [Test]
        public void NestedBadToString_IsDropped_WithoutEscapingTryCoerce()
        {
            AssertDropped(new List<object> { new ThrowingToString() }, DefaultLimits());
            AssertDropped(new List<object> { new NullToString() }, DefaultLimits());
        }

        [Test]
        public void NestedThrowingEnumerator_IsDropped_WithoutEscapingTryCoerce()
        {
            AssertDropped(new ThrowingCollection(), DefaultLimits());
        }

        [Test]
        public void NestedBadValue_DropsOnlyThatParameter_NotTheWholeEvent()
        {
            RecordingTransport transport = new RecordingTransport();
            TrackingSystem tracker = new TrackingSystem(
                new TrackingConfig(),
                transport,
                new FakeClock(TestEvents.T0),
                new FakeRuntimeInfo(TestConstants.TEST_PLATFORM, TestConstants.TEST_APP_VERSION),
                startWorker: false,
                logger: NullTrackingLogger.Instance);

            bool accepted = tracker.SendEvent(
                "partial",
                new Dictionary<string, object>
                {
                    ["bad"] = new List<object> { new ThrowingToString() },
                    ["good"] = 42,
                });
            tracker.Flush();

            Assert.IsTrue(accepted);
            Assert.AreEqual(1, transport.Events.Count);
            Assert.IsFalse(transport.Events[0].Payload.ContainsKey("bad"));
            Assert.AreEqual(42, transport.Events[0].Payload["good"]);
        }

        [Test]
        public void NullToString_IsDropped()
        {
            AssertDropped(new NullToString(), DefaultLimits());
        }

        [Test]
        public void UnknownType_BecomesGuardedInvariantString()
        {
            object coerced = Coerce(new Formattable());
            Assert.AreEqual("formatted-invariant", coerced);
        }

        [Test]
        public void OverSizedStringValue_IsDropped()
        {
            PayloadLimits limits = new PayloadLimits(256, maxSerializedValueUtf8Bytes: 8, 64, 32_768);
            AssertDropped(new string('x', 9), limits);
            // At the cap it still passes.
            Assert.IsTrue(PayloadCoercion.TryCoerce(new string('x', 8), in limits, out object _));
        }

        [Test]
        public void NestedValue_OverItemCap_IsDropped()
        {
            PayloadLimits limits = new PayloadLimits(maxNestedItemsPerValue: 2, 8_192, 64, 32_768);
            AssertDropped(new List<object> { 1, 2, 3 }, limits);
            Assert.IsTrue(PayloadCoercion.TryCoerce(new List<object> { 1, 2 }, in limits, out object _));
        }

        [Test]
        public void NestedValue_BeyondDepthCap_IsDropped_InsteadOfOverflowingTheStack()
        {
            // 40 levels of single-entry maps: only 40 nodes, so the item cap cannot fire — this isolates
            // PayloadJson's depth cap of 32. A cyclic caller graph fails the same way instead of recursing.
            object deep = "leaf";
            for (int i = 0; i < 40; i++)
            {
                deep = new Dictionary<string, object> { ["inner"] = deep };
            }

            AssertDropped(deep, DefaultLimits());

            object shallow = "leaf";
            for (int i = 0; i < 8; i++)
            {
                shallow = new Dictionary<string, object> { ["inner"] = shallow };
            }
            PayloadLimits limits = DefaultLimits();
            Assert.IsTrue(
                PayloadCoercion.TryCoerce(shallow, in limits, out object _),
                "nesting well inside the cap must still coerce");
        }

        [Test]
        public void NestedValue_EnforcesUtf8CapWhileWriting()
        {
            PayloadLimits limits = new PayloadLimits(256, maxSerializedValueUtf8Bytes: 8, 64, 32_768);

            AssertDropped(new List<object> { "123456" }, limits); // ["123456"] is 10 bytes
            Assert.IsTrue(PayloadCoercion.TryCoerce(
                new List<object> { "1234" }, in limits, out object coerced)); // ["1234"] is 8 bytes
            Assert.AreEqual("[\"1234\"]", coerced);
        }

        [Test]
        public void NestedString_EscapesQuotesBackslashesAndControlCharacters()
        {
            // Also exercises TryWriteString's escape-aware byte accounting (+1 per short escape, +5 per \uXXXX).
            object coerced = Coerce(new List<object> { "a\"b\\c\nd\te\u0001f" });

            Assert.AreEqual("[\"a\\\"b\\\\c\\nd\\te\\u0001f\"]", coerced);
        }

        [Test]
        public void NestedNonFiniteNumbers_RideAsJsonStrings_NotBareTokens()
        {
            // Bare NaN/Infinity are not valid JSON numbers, so the writer quotes them (documented degrade).
            object coerced = Coerce(new List<object>
            {
                double.NaN, double.PositiveInfinity, double.NegativeInfinity,
            });

            Assert.AreEqual("[\"NaN\",\"Infinity\",\"-Infinity\"]", coerced);
        }

        [Test]
        public void NestedNonGenericDictionary_BecomesJsonObject()
        {
            // A Hashtable misses the IDictionary<string, object> case and must still hit the legacy branch.
            Hashtable legacy = new Hashtable { ["a"] = "b" };

            Assert.AreEqual("{\"a\":\"b\"}", Coerce(legacy));
        }

        private static IEnumerable LazySequence()
        {
            yield return 1;
            yield return 2;
        }

        private sealed class ThrowingToString
        {
            public override string ToString() => throw new InvalidOperationException("boom");
        }

        private sealed class NullToString
        {
            public override string ToString() => null;
        }

        private sealed class Formattable : IFormattable
        {
            public string ToString(string format, IFormatProvider formatProvider) => "formatted-invariant";
        }

        private sealed class ThrowingCollection : ICollection
        {
            public int Count => 1;
            public bool IsSynchronized => false;
            public object SyncRoot => this;

            public void CopyTo(Array array, int index)
            {
                throw new InvalidOperationException("boom");
            }

            public IEnumerator GetEnumerator()
            {
                throw new InvalidOperationException("boom");
            }
        }
    }
}
