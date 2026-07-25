using System.Collections.Generic;
using System.Threading;
using NUnit.Framework;

namespace DmytroUdovychenko.Tracking.Tests
{
    public class UnityWebRequestSenderTests
    {
        [Test]
        public void PostAsync_AlreadyCancelledToken_ReturnsTransientFailureWithoutSending()
        {
            UnityWebRequestSender sender = new UnityWebRequestSender();
            using (CancellationTokenSource cts = new CancellationTokenSource())
            {
                cts.Cancel();

                TransportSendResult result = sender.PostAsync(
                    TestConstants.FAKE_ENDPOINT_TRACK, "{}", new Dictionary<string, string>(),
                    TrackingConfig.DEFAULT_HTTP_TIMEOUT, cts.Token)
                    .GetAwaiter().GetResult().Classification;

                Assert.AreEqual(TransportSendResult.TransientFailure, result);
            }
        }
    }
}
