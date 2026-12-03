using System;
using System.IO;
using NUnit.Framework;
using UnityEngine;

namespace MTD.Tests
{
    public class TConnectTableColourTests
    {
        readonly Guid id = TestSamples.TableId(4);
        MtdConnectionSettings broker = new MtdConnectionSettings { Host = "nats.test" };
        string folder;
        TConnectTableColours colours;

        [SetUp]
        public void SetUp()
        {
            folder = Path.Combine(Path.GetTempPath(), "mtd-colours-" + Guid.NewGuid().ToString("N"));
            colours = new TConnectTableColours(broker, folder);
        }

        [TearDown]
        public void TearDown()
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
        }

        byte[] Info(string colour) => TestSamples.Bytes($"{{\"tableId\":\"{id}\",\"tableNumber\":\"77\",\"colourSetting\":{colour}}}");

        [Test]
        public void DashboardEditBeforeSummary_SurvivesRestartAndStaysOnItsBroker()
        {
            string subject = $"tcsjh.services.tconnect.table.{id}.mtdtableinfo";
            Assert.AreEqual(subject, MtdTopics.TableInfoSubject(id));
            Assert.AreEqual("tcsjh.services.tconnect.table.*.mtdtableinfo", MtdTopics.TableInfoSubject());
            Assert.IsTrue(colours.Apply(subject, Info("\"#31ab76BF\""), out Guid changed, out string problem), problem);
            Assert.AreEqual(id, changed);
            Assert.IsFalse(colours.Apply(subject, Info("\"#31AB76BF\""), out _, out _));
            var restarted = new TConnectTableColours(broker, folder);
            Assert.AreEqual(new Color32(0x31, 0xab, 0x76, 0xbf), restarted.Get(id));
            Assert.IsNull(restarted.Get(TestSamples.TableId(5)));
            var otherBroker = broker;
            otherBroker.Port = 4223;
            Assert.IsNull(new TConnectTableColours(otherBroker, folder).Get(id));
            Assert.IsTrue(restarted.Apply(subject, Info("null"), out _, out problem), problem);
            Assert.IsNull(new TConnectTableColours(broker, folder).Get(id));
        }

        [Test]
        public void MismatchedMalformedAndNumberOnlyUpdatesPreserveExistingColour()
        {
            string subject = MtdTopics.TableInfoSubject(id);
            byte[] good = Info("\"#113355\"");
            Assert.IsTrue(colours.Apply(subject, good, out _, out _));
            Assert.IsFalse(colours.Apply(MtdTopics.TableInfoSubject(TestSamples.TableId(5)), good, out _, out _));
            Assert.IsFalse(colours.Apply(MtdTopics.TableSummary("site", id), good, out _, out _));
            Assert.IsFalse(colours.Apply(subject, TestSamples.Bytes($"{{\"TableId\":\"{id}\",\"TableNumber\":\"55\"}}"), out _, out _));
            foreach (string value in new[] { "\"#nothex\"", "123456", "{}", "true" })
                Assert.IsFalse(colours.Apply(subject, Info(value), out _, out _));
            Assert.IsFalse(colours.Apply(subject, TestSamples.Bytes("{"), out _, out _));
            Assert.AreEqual(new Color32(0x11, 0x33, 0x55, 255), colours.Get(id));
        }

        [TestCase("roulette-power-reel.json")]
        [TestCase("sicbo.json")]
        public void VisibleWidgetFollowsDashboardThenDdsThenDashboard(string sample)
        {
            var root = new GameObject("MTD colour test");
            try
            {
                var layout = MtdUiLoader.Load("Columns4K", MtdOrientation.Landscape, 6, root.transform).Layout;
                var display = root.AddComponent<MtdDisplayController>();
                var dds = TestSamples.ReadMessage(sample);
                dds.TableId = id;
                var snapshot = SnapshotParser.Parse(dds);
                var registry = new TableRegistry(35);
                void ReceiveDds()
                {
                    snapshot = SnapshotParser.Parse(dds);
                    var change = registry.Apply(snapshot, 1);
                    colours.ObserveDds(snapshot, change, out string problem);
                    Assert.IsNull(problem);
                    display.RefreshTable(snapshot, change);
                }
                display.Initialise(layout, _ => snapshot, findServerColour: colours.Get);
                ReceiveDds();
                display.SetSlot(0, snapshot);
                var view = layout.slots[0].GetComponentInChildren<ColumnView>();
                Assert.AreEqual(dds.TableNumber, snapshot.TableNumber);
                string subject = MtdTopics.TableInfoSubject(id);
                Assert.IsTrue(colours.Apply(subject, Info("\"#336699FF\""), out _, out _));
                display.RefreshColour(id);
                Assert.AreEqual((Color)new Color32(0x33, 0x66, 0x99, 255), view.headerTint.color);
                ReceiveDds();
                Assert.AreEqual((Color)new Color32(0x33, 0x66, 0x99, 255), view.bodyTint.color);
                dds.MTDColourSetting = "#ABCDEF";
                ReceiveDds();
                Assert.AreEqual((Color)new Color32(0xab, 0xcd, 0xef, 255), view.bodyTint.color);
                Assert.IsNull(new TConnectTableColours(broker, folder).Get(id));
                Assert.IsTrue(colours.Apply(subject, Info("\"#765432\""), out _, out _));
                display.RefreshColour(id);
                Assert.AreEqual((Color)new Color32(0x76, 0x54, 0x32, 255), view.bodyTint.color);
                Assert.IsTrue(colours.Apply(subject, Info("\" \""), out _, out _));
                display.RefreshColour(id);
                Assert.AreEqual((Color)new Color32(0xab, 0xcd, 0xef, 255), view.bodyTint.color);
                dds.MTDColourSetting = "";
                Assert.AreEqual(layout.defaultColour, display.ColourOf(SnapshotParser.Parse(dds)));
            }
            finally { UnityEngine.Object.DestroyImmediate(root); }
        }

        [Test]
        public void LegacyDashboardCacheLearnsFirstValidDdsColourAndPersistsBaseline()
        {
            string subject = MtdTopics.TableInfoSubject(id);
            colours.Apply(subject, Info("\"#3377aa\""), out _, out _);
            string cacheFile = Directory.GetFiles(folder, "MtdTableColours-*.json")[0];
            File.WriteAllText(cacheFile, $"{{\"{id}\":\"#3377AAFF\"}}");
            colours = new TConnectTableColours(broker, folder);

            var registry = new TableRegistry(35);
            var message = TestSamples.Roulette(4, "19");
            var start = DateTimeOffset.UtcNow;
            bool Receive(string hex, int seconds)
            {
                message.MTDColourSetting = hex;
                message.EventTime = start.AddSeconds(seconds);
                var snapshot = SnapshotParser.Parse(message);
                return colours.ObserveDds(snapshot, registry.Apply(snapshot, 0), out _);
            }

            Assert.IsFalse(Receive("#112233", 1)); // First report, different from the dashboard.
            colours = new TConnectTableColours(broker, folder);
            Assert.IsFalse(Receive("#112233FF", 2)); // Same colour, alternate encoding.
            Assert.IsFalse(Receive("invalid", 3));
            Assert.IsFalse(Receive("#445566", 1)); // Older than the last accepted summary.
            Assert.AreEqual(new Color32(0x33, 0x77, 0xaa, 255), colours.Get(id));

            message.TableId = TestSamples.TableId(5);
            Assert.IsFalse(Receive("#445566", 4));
            Assert.AreEqual(new Color32(0x33, 0x77, 0xaa, 255), colours.Get(id));
            message.TableId = id;
            Assert.IsTrue(Receive("#445566", 5));
            Assert.IsNull(colours.Get(id));
            Assert.IsNull(new TConnectTableColours(broker, folder).Get(id));
        }
    }
}
