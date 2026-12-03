using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;

namespace MTD.Tests
{
    public class TConnectSlotTests
    {
        readonly Guid display = Guid.NewGuid();
        readonly Dictionary<string, byte[]> entries = new Dictionary<string, byte[]>();
        readonly TConnectSlots config = new TConnectSlots();
        static Guid Id(int number) => TestSamples.TableId(number);

        internal static byte[] Entry(Guid display, int slot, string type, uint interval, params int[] tables) =>
            TestSamples.Bytes(MtdJson.Serialize(new { DisplayId = display, SlotNumber = slot, Type = type,
                RotationInterval = interval, Tables = tables.Select(n => new { TableId = Id(n) }).ToArray() }));

        void Put(int slot, string type, uint interval, params int[] ids)
        {
            entries[MtdTopics.SlotConfigPrefix(display) + slot] = Entry(display, slot, type, interval, ids);
            Assert.IsNull(config.Apply(display, entries));
        }

        [SetUp]
        public void Reset()
        {
            entries.Clear();
            config.Apply(display, entries);
        }

        [TestCase(SwitchingMode.Pages)]
        [TestCase(SwitchingMode.SlotBySlot)]
        public void SicBoStaysInSlotTwoWhenRouletteClosesOrTimesOut(SwitchingMode mode)
        {
            var board = new TConnectBoardRotation(new RotationSettings { SlotCount = 4, Mode = mode, DwellSeconds = 3 });
            Put(1, "FIXED", 0, 25);
            Put(2, "FIXED", 0, 1);
            var registry = new TableRegistry(35);
            var sicBo = TestSamples.ReadMessage("sicbo.json");
            sicBo.TableId = Id(1);
            var roulette = TestSamples.Roulette(25, "18");
            bool skipClosed = true;
            bool CanShow(Guid id) => registry.TryGet(id, out var state) && TableSelection.CanDisplay(state, _ => true, skipClosed);
            // Only Roulette is in the available list. Sic Bo's explicit assignment is sufficient.
            void Apply(double now) => board.SetEligible(config, new[] { Id(25) }, CanShow, now);
            registry.Apply(SnapshotParser.Parse(sicBo), 0);
            Apply(0);
            Assert.IsNull(board.Slots[0]);
            Assert.AreEqual(Id(1), board.Slots[1]);
            registry.Apply(SnapshotParser.Parse(roulette), 1);
            Apply(1);
            Assert.AreEqual(Id(25), board.Slots[0]);
            roulette.TableOpen = false;
            registry.Apply(SnapshotParser.Parse(roulette), 2);
            Apply(2);
            board.Tick(20);
            Assert.IsNull(board.Slots[0]);
            Assert.AreEqual(Id(1), board.Slots[1]);
            skipClosed = false;
            Apply(21);
            Assert.AreEqual(Id(25), board.Slots[0]);
            registry.Apply(SnapshotParser.Parse(sicBo), 38);
            registry.Tick(38);
            Apply(38);
            Assert.IsNull(board.Slots[0]);
            Assert.AreEqual(Id(1), board.Slots[1]);
            roulette.TableOpen = true;
            registry.Apply(SnapshotParser.Parse(roulette), 39);
            Apply(39);
            Assert.AreEqual(Id(25), board.Slots[0]);
        }

        [TestCase(SwitchingMode.Pages)]
        [TestCase(SwitchingMode.SlotBySlot)]
        public void ServerClocksAndLocalSwitchingShareOnlyUnassignedPositions(SwitchingMode mode)
        {
            var board = new TConnectBoardRotation(new RotationSettings { SlotCount = 4, Mode = mode,
                DwellSeconds = 12, SettleSeconds = 0, SlotIntervals = new[] { 19, 19, 19, 12 } });
            Put(1, "ROTATION", 3, 8, 9);
            Put(2, "FIXED", 0, 1);
            Put(3, "ROTATION", 7, 4, 5);
            Put(6, "FIXED", 0, 6); // Outside the four-slot layout.
            var roster = new[] { 6, 2, 8, 1, 3, 5 }.Select(Id).ToArray();
            board.SetEligible(config, roster, _ => true, 0);
            board.Tick(0);
            CollectionAssert.AreEqual(new[] { Id(8), Id(1), Id(4), Id(2) }, board.Slots);
            board.Tick(3);
            Assert.AreEqual(Id(9), board.Slots[0]);
            board.Tick(7);
            Assert.AreEqual(Id(5), board.Slots[2]);
            board.Tick(12);
            Assert.AreEqual(Id(3), board.Slots[3]);
            board.SetEligible(config, roster, id => id != Id(4) && id != Id(5), 13);
            Assert.IsNull(board.Slots[2]);
            Put(3, "MEDIA", 0);
            Put(1, "FIXED", 0); // Intentionally empty.
            board.SetEligible(config, roster, _ => true, 14);
            Assert.IsNull(board.Slots[0]);
            Assert.IsNull(board.Slots[2]);
            Assert.AreEqual(Id(1), board.Slots[1]);
        }

        [Test]
        public void PermanentRotationHoldsUntilIneligibleAndDeletedAssignmentsRestoreLocalPages()
        {
            var board = new TConnectBoardRotation(new RotationSettings { SlotCount = 4 });
            var roster = new[] { 4, 3, 2, 1 }.Select(Id).ToArray();
            Put(2, "ROTATION", 0, 1, 2);
            board.SetEligible(config, roster, _ => true, 0);
            board.Tick(3600);
            Assert.AreEqual(Id(1), board.Slots[1]);
            board.SetEligible(config, roster, id => id != Id(1), 3601);
            Assert.AreEqual(Id(2), board.Slots[1]);
            entries.Clear();
            config.Apply(display, entries);
            board.SetEligible(config, roster, _ => true, 3602);
            CollectionAssert.AreEqual(roster, board.Slots);
        }

        [Test]
        public void InvalidRecordKeepsItsLastAssignmentAndDeletionReleasesIt()
        {
            Put(2, "FIXED", 0, 1);
            int version = config.Version;
            string key = MtdTopics.SlotConfigPrefix(display) + "2";
            entries[key] = Entry(Guid.NewGuid(), 2, "FIXED", 0, 17);
            Assert.IsNotNull(config.Apply(display, entries));
            entries[key] = Entry(display, 3, "FIXED", 0, 17);
            Assert.IsNotNull(config.Apply(display, entries));
            Assert.AreEqual(version, config.Version);
            Assert.AreEqual(Id(1), config.ByNumber[2].Tables.Single());
            entries.Clear();
            Assert.IsNull(config.Apply(display, entries));
            Assert.IsEmpty(config.ByNumber);
        }
    }
}
