using NUnit.Framework;
using UnityEngine;

namespace DmytroUdovychenko.Tracking.Tests
{
    public class TrackingSdkSettingsTests
    {
        [Test]
        public void LoadDefault_NoAssetPresent_ReturnsNull()
        {
            TrackingSdkSettings existing = TrackingSdkSettings.LoadDefault();
            // Skip (don't fail) if the project happens to ship the asset — e.g. created by the setup wizard.
            if (existing != null)
            {
                Assert.Ignore("A Resources/TrackingSdkSettings asset is present; the no-asset case cannot be exercised here.");
            }
            Assert.IsNull(existing);
        }

        [Test]
        public void CreateInstance_DefaultValues_MatchDocumentedDefaults()
        {
            TrackingSdkSettings settings = ScriptableObject.CreateInstance<TrackingSdkSettings>();

            Assert.AreEqual(string.Empty, settings.DefaultUserId);
            Assert.AreEqual(ServerEnvironment.FakeServer, settings.DefaultServer);
            Assert.AreEqual(string.Empty, settings.CustomEndpoint);
            Assert.AreEqual(TrackingLogLevel.Warning, settings.MinLogLevel);
            Assert.AreEqual(string.Empty, settings.ApiKey);
            Assert.AreEqual(string.Empty, settings.EncryptionKey);
        }
    }
}
