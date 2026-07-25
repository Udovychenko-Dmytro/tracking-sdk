using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using NUnit.Framework;
using UnityEditor.PackageManager;

namespace DmytroUdovychenko.Tracking.Tests
{
    /// <summary>
    /// Pins the client/server wire contract: the protocol numbers and type whitelists live in both C# and
    /// <c>track.php</c>, previously linked only by a comment, so nothing caught them drifting apart.
    /// </summary>
    /// <remarks>Reads the receiver from the resolved package path, so it works for an embedded package and
    /// for one restored into <c>Library/PackageCache</c>. Ignores itself when the file is absent.</remarks>
    public class ProtocolContractTests
    {
        private static string ReceiverSource()
        {
            PackageInfo package = PackageInfo.FindForAssembly(typeof(TrackingSystem).Assembly);
            if (package == null || string.IsNullOrEmpty(package.resolvedPath))
            {
                Assert.Ignore("Package path unavailable — cannot locate track.php.");
            }
            string path = Path.Combine(package.resolvedPath, "Documentation~", "track.php");
            if (!File.Exists(path))
            {
                Assert.Ignore($"track.php not present at {path} (Documentation~ may be excluded).");
            }
            return File.ReadAllText(path);
        }

        // `const NAME = <int>;` — the receiver declares every protocol number this way.
        private static int PhpIntConstant(string source, string name)
        {
            Match match = Regex.Match(source, @"const\s+" + Regex.Escape(name) + @"\s*=\s*(-?\d+)\s*;");
            Assert.IsTrue(match.Success, $"track.php must declare `const {name}`");
            return int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        }

        // `const NAME = ['a', 'b'];` — returns the quoted members in declaration order.
        private static List<string> PhpStringArrayConstant(string source, string name)
        {
            Match match = Regex.Match(source, @"const\s+" + Regex.Escape(name) + @"\s*=\s*\[(.*?)\]\s*;");
            Assert.IsTrue(match.Success, $"track.php must declare `const {name}`");
            List<string> members = new List<string>();
            foreach (Match member in Regex.Matches(match.Groups[1].Value, @"'([^']*)'"))
            {
                members.Add(member.Groups[1].Value);
            }
            return members;
        }

        [Test]
        public void EnvelopeVersion_MatchesTheSerializer()
        {
            Assert.AreEqual(
                EventSerializer.FORMAT_VERSION,
                PhpIntConstant(ReceiverSource(), "FORMAT_VERSION"),
                "a batch the client writes would be rejected wholesale as an unsupported version");
        }

        [Test]
        public void ReportVersion_MatchesTheAcknowledgementValidator()
        {
            Assert.AreEqual(
                AcknowledgementParser.SUPPORTED_REPORT_VERSION,
                PhpIntConstant(ReceiverSource(), "REPORT_VERSION"),
                "every acknowledgement would fail validation and complete the whole batch as not-accepted");
        }

        [Test]
        public void EventNameByteCap_MatchesTheProtocolPolicy()
        {
            Assert.AreEqual(
                EventNamePolicy.MAX_UTF8_BYTE_COUNT,
                PhpIntConstant(ReceiverSource(), "MAX_NAME_UTF8_BYTES"),
                "names valid on one side would be rejected on the other");
        }

        [Test]
        public void EventTypeWhitelist_MatchesTrackingEventType()
        {
            CollectionAssert.AreEquivalent(
                new[] { TrackingEventType.EVENT, TrackingEventType.DATA_DELETION_REQUEST },
                PhpStringArrayConstant(ReceiverSource(), "VALID_TYPES"),
                "the receiver must accept exactly the event types the SDK produces");
        }

        [Test]
        public void PayloadTypeWhitelist_CoversEveryTagTheEncoderWritesForValidValues()
        {
            List<string> whitelist = PhpStringArrayConstant(ReceiverSource(), "VALID_PAYLOAD_TYPES");

            // The tags EventSerializer.Encode emits for the coercion whitelist (string/bool/int/long/float/double).
            CollectionAssert.AreEquivalent(
                new[] { "s", "b", "i", "l", "f", "d" },
                whitelist,
                "a tag the encoder writes but the receiver does not accept would quarantine valid events");
        }

        [Test]
        public void PayloadTypeWhitelist_DeliberatelyExcludesTheNullPoisonMarker()
        {
            // `t = "n"` marks a poisoned event (a null payload value). Its absence here is load-bearing:
            // the receiver must reject such an event rather than store it. See DESIGN.md.
            CollectionAssert.DoesNotContain(
                PhpStringArrayConstant(ReceiverSource(), "VALID_PAYLOAD_TYPES"),
                "n",
                "accepting \"n\" would let a known-broken event into the database");
        }
    }
}
