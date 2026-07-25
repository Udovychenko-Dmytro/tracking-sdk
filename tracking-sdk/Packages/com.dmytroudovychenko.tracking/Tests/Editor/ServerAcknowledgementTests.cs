using System.Collections.Generic;
using NUnit.Framework;

namespace DmytroUdovychenko.Tracking.Tests
{
    /// <summary>
    /// Covers the acknowledgement contract types (<see cref="ServerAcknowledgement"/>,
    /// <see cref="TransportSendOutcome"/>) — their by-construction invariants — and the exhaustive
    /// <see cref="ServerAcknowledgementValidator.IsConsistent"/> predicate.
    /// </summary>
    public class ServerAcknowledgementTests
    {
        [Test]
        public void DefaultAcknowledgement_IsLegacySafe()
        {
            ServerAcknowledgement ack = default;
            Assert.AreEqual(0, ack.ReportVersion);
            Assert.IsNotNull(ack.RejectedIndices, "empty, never null — safe on default");
            Assert.AreEqual(0, ack.RejectedIndices.Count);
            Assert.IsFalse(ack.HasQuarantineStatus);
            Assert.IsTrue(ack.QuarantineStored, "an absent optional status is not itself a reported failure");
        }

        [Test]
        public void DefaultOutcome_HasUnsetResult()
        {
            TransportSendOutcome outcome = default;
            Assert.AreEqual(0, (int)outcome.Result, "Result == 0 is the reserved unset value");
            Assert.AreEqual(0, outcome.Acknowledgement.ReportVersion);
        }

        [Test]
        public void Acknowledgement_DefensivelyCopiesRejectedIndices()
        {
            List<int> source = new List<int> { 3, 7 };
            ServerAcknowledgement ack = new ServerAcknowledgement(1, true, 0, 2, source);
            source[0] = 999;
            source.Add(1000);
            Assert.AreEqual(2, ack.RejectedIndices.Count);
            Assert.AreEqual(3, ack.RejectedIndices[0]);
            Assert.AreEqual(7, ack.RejectedIndices[1]);
        }

        [Test]
        public void ParserCarriesAnExplicitQuarantineFailure_ButKeepsMissingStatusLegacySafe()
        {
            Assert.IsTrue(AcknowledgementParser.TryParse(
                "{\"reportVersion\":1,\"ok\":true,\"received\":1,\"invalid\":1,"
                + "\"rejectedIndices\":[1],\"quarantineStored\":false}",
                out ServerAcknowledgement failed));
            Assert.IsTrue(failed.HasQuarantineStatus);
            Assert.IsFalse(failed.QuarantineStored);

            Assert.IsTrue(AcknowledgementParser.TryParse(
                "{\"reportVersion\":1,\"ok\":true,\"received\":1,\"invalid\":1,"
                + "\"rejectedIndices\":[1]}",
                out ServerAcknowledgement legacy));
            Assert.IsFalse(legacy.HasQuarantineStatus);
            Assert.IsTrue(legacy.QuarantineStored);

            Assert.IsTrue(AcknowledgementParser.TryParse(
                "{\"reportVersion\":1,\"ok\":true,\"received\":1,\"invalid\":1,"
                + "\"rejectedIndices\":[1],\"meta\":{\"quarantineStored\":false}}",
                out ServerAcknowledgement nestedOnly));
            Assert.IsFalse(nestedOnly.HasQuarantineStatus,
                "a same-named nested field is not the receiver's top-level protocol status");
            Assert.IsTrue(nestedOnly.QuarantineStored);

            Assert.IsTrue(AcknowledgementParser.TryParse(
                "{\"reportVersion\":1,\"ok\":true,\"received\":1,\"invalid\":1,"
                + "\"rejectedIndices\":[1],\"quarantineStored\":true}",
                out ServerAcknowledgement stored));
            Assert.IsTrue(stored.HasQuarantineStatus);
            Assert.IsTrue(stored.QuarantineStored);
        }

        [Test]
        public void OutcomeFactories_CarryTheExpectedClassification()
        {
            Assert.AreEqual(TransportSendResult.Delivered, TransportSendOutcome.DeliveredWithoutAcknowledgement.Result);
            Assert.AreEqual(0, TransportSendOutcome.DeliveredWithoutAcknowledgement.Acknowledgement.ReportVersion);
            Assert.AreEqual(TransportSendResult.TransientFailure, TransportSendOutcome.TransientFailure.Result);
            Assert.AreEqual(TransportSendResult.PermanentFailure, TransportSendOutcome.PermanentFailure.Result);

            ServerAcknowledgement ack = new ServerAcknowledgement(1, true, 5, 0, null);
            TransportSendOutcome delivered = TransportSendOutcome.Delivered(ack);
            Assert.AreEqual(TransportSendResult.Delivered, delivered.Result);
            Assert.AreEqual(1, delivered.Acknowledgement.ReportVersion);
        }

        [Test]
        public void IsConsistent_AcceptsAWellFormedReport()
        {
            ServerAcknowledgement ack = new ServerAcknowledgement(1, true, 18, 2, new[] { 3, 17 });
            Assert.IsTrue(ServerAcknowledgementValidator.IsConsistent(20, ack));
        }

        [Test]
        public void IsConsistent_AcceptsAllAcceptedReport()
        {
            ServerAcknowledgement ack = new ServerAcknowledgement(1, true, 5, 0, null);
            Assert.IsTrue(ServerAcknowledgementValidator.IsConsistent(5, ack));
        }

        [Test]
        public void IsConsistent_RejectsWrongReportVersion()
        {
            Assert.IsFalse(ServerAcknowledgementValidator.IsConsistent(5, new ServerAcknowledgement(0, true, 5, 0, null)));
            Assert.IsFalse(ServerAcknowledgementValidator.IsConsistent(5, new ServerAcknowledgement(2, true, 5, 0, null)));
        }

        [Test]
        public void IsConsistent_RejectsNotOk()
        {
            Assert.IsFalse(ServerAcknowledgementValidator.IsConsistent(5, new ServerAcknowledgement(1, false, 5, 0, null)));
        }

        [Test]
        public void IsConsistent_RejectsCountMismatch()
        {
            // invalid=2 but rejectedIndices has 1 entry (the sum-only check's classic hole).
            Assert.IsFalse(ServerAcknowledgementValidator.IsConsistent(20, new ServerAcknowledgement(1, true, 18, 2, new[] { 3 })));
        }

        [Test]
        public void IsConsistent_RejectsReceivedMismatch()
        {
            // received should be batchCount - rejected = 19, not 18.
            Assert.IsFalse(ServerAcknowledgementValidator.IsConsistent(20, new ServerAcknowledgement(1, true, 18, 1, new[] { 3 })));
        }

        [Test]
        public void IsConsistent_RejectsOutOfRangeIndex()
        {
            Assert.IsFalse(ServerAcknowledgementValidator.IsConsistent(5, new ServerAcknowledgement(1, true, 4, 1, new[] { 5 })));
            Assert.IsFalse(ServerAcknowledgementValidator.IsConsistent(5, new ServerAcknowledgement(1, true, 4, 1, new[] { -1 })));
        }

        [Test]
        public void IsConsistent_RejectsDuplicateIndex()
        {
            Assert.IsFalse(ServerAcknowledgementValidator.IsConsistent(5, new ServerAcknowledgement(1, true, 3, 2, new[] { 2, 2 })));
        }
    }
}
