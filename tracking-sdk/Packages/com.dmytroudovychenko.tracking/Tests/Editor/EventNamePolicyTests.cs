using System.Text;
using NUnit.Framework;

namespace DmytroUdovychenko.Tracking.Tests
{
    /// <summary>
    /// Covers <see cref="EventNamePolicy.TryNormalize"/> (trim, non-empty, UTF-8 byte cap, case-sensitivity)
    /// and <see cref="TrackingConfig.EffectiveMaxEventNameUtf8Bytes"/> clamping.
    /// </summary>
    public class EventNamePolicyTests
    {
        private const int CAP = EventNamePolicy.MAX_UTF8_BYTE_COUNT;

        [Test]
        public void Null_IsRejected()
        {
            Assert.IsFalse(EventNamePolicy.TryNormalize(null, CAP, out string normalized));
            Assert.IsNull(normalized);
        }

        [Test]
        public void EmptyOrWhitespace_IsRejected()
        {
            Assert.IsFalse(EventNamePolicy.TryNormalize(string.Empty, CAP, out _));
            Assert.IsFalse(EventNamePolicy.TryNormalize("   ", CAP, out _));
            Assert.IsFalse(EventNamePolicy.TryNormalize("\t\n", CAP, out _));
        }

        [Test]
        public void ValidName_TrimsToCanonicalForm()
        {
            Assert.IsTrue(EventNamePolicy.TryNormalize("  level_up  ", CAP, out string normalized));
            Assert.AreEqual("level_up", normalized);
        }

        [Test]
        public void NonBreakingSpacePadding_IsTrimmed()
        {
            // NBSP (U+00A0) — C# Trim() is Unicode-aware; the receiver must match this (parity test).
            Assert.IsTrue(EventNamePolicy.TryNormalize(" purchase ", CAP, out string normalized));
            Assert.AreEqual("purchase", normalized);
        }

        [Test]
        public void Name_IsCaseSensitive()
        {
            Assert.IsTrue(EventNamePolicy.TryNormalize("LevelUp", CAP, out string upper));
            Assert.IsTrue(EventNamePolicy.TryNormalize("levelup", CAP, out string lower));
            Assert.AreNotEqual(upper, lower);
        }

        [Test]
        public void NameAtByteCap_IsAccepted()
        {
            string name = new string('a', CAP);
            Assert.AreEqual(CAP, Encoding.UTF8.GetByteCount(name));
            Assert.IsTrue(EventNamePolicy.TryNormalize(name, CAP, out string normalized));
            Assert.AreEqual(name, normalized);
        }

        [Test]
        public void NameOverByteCap_IsRejected()
        {
            Assert.IsFalse(EventNamePolicy.TryNormalize(new string('a', CAP + 1), CAP, out _));
        }

        [Test]
        public void ByteCap_MeasuresUtf8Bytes_NotChars()
        {
            // '€' is 3 UTF-8 bytes; 43 of them = 129 bytes > 128, though only 43 chars.
            string name = new string('€', 43);
            Assert.AreEqual(129, Encoding.UTF8.GetByteCount(name));
            Assert.IsFalse(EventNamePolicy.TryNormalize(name, CAP, out _));
        }

        [Test]
        public void EffectiveCap_ClampsBelowOneToOne()
        {
            Assert.AreEqual(1, new TrackingConfig { MaxEventNameUtf8Bytes = 0 }.EffectiveMaxEventNameUtf8Bytes);
            Assert.AreEqual(1, new TrackingConfig { MaxEventNameUtf8Bytes = -5 }.EffectiveMaxEventNameUtf8Bytes);
        }

        [Test]
        public void EffectiveCap_ClampsAboveProtocolMaxToProtocolMax()
        {
            Assert.AreEqual(CAP, new TrackingConfig { MaxEventNameUtf8Bytes = 9999 }.EffectiveMaxEventNameUtf8Bytes);
        }

        [Test]
        public void EffectiveCap_PassesThroughInRange()
        {
            Assert.AreEqual(32, new TrackingConfig { MaxEventNameUtf8Bytes = 32 }.EffectiveMaxEventNameUtf8Bytes);
        }
    }
}
