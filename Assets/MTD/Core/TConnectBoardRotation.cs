using System;
using System.Collections.Generic;
using System.Linq;

namespace MTD
{
    // Server-owned positions have independent clocks. Only the remaining physical positions
    // share a local page (or use the local per-slot clocks).
    internal sealed class TConnectBoardRotation
    {
        readonly RotationSettings settings;
        readonly Guid?[] shown;
        readonly TConnectSlot[] definitions;
        readonly RotationController[] assigned;
        int[] localPositions = Array.Empty<int>();
        RotationController local;
        bool localPagePresented;

        public TConnectBoardRotation(RotationSettings settings)
        {
            this.settings = settings;
            shown = new Guid?[settings.SlotCount];
            definitions = new TConnectSlot[shown.Length];
            assigned = new RotationController[shown.Length];
        }

        public event Action<int, Guid?> SlotChanged;
        public event Action PagePresented;
        public IReadOnlyList<Guid?> Slots => shown;

        public int SetEligible(TConnectSlots config, IReadOnlyList<Guid> roster, Func<Guid, bool> canShow, double now)
        {
            var reserved = new HashSet<Guid>();
            int count = 0;
            for (int i = 0; i < shown.Length; i++)
            {
                if (!config.ByNumber.ContainsKey(i + 1))
                {
                    assigned[i] = null;
                    definitions[i] = null;
                }
            }
            foreach (var entry in config.ByNumber)
            {
                int slot = entry.Key - 1;
                var definition = entry.Value;
                // Reserve the entire configured pool, including quiet tables and slots beyond
                // the selected layout, so an assigned table can never spill into a local slot.
                var pool = new List<Guid>();
                foreach (Guid id in definition.Tables)
                    if (reserved.Add(id) && slot < shown.Length && canShow(id)) pool.Add(id);
                if (slot >= shown.Length) continue;

                if (!definition.SameAs(definitions[slot]))
                {
                    definitions[slot] = definition;
                    assigned[slot] = new RotationController(new RotationSettings
                    {
                        SlotCount = 1, Mode = SwitchingMode.SlotBySlot,
                        DwellSeconds = definition.IntervalSeconds == 0 ? double.PositiveInfinity : definition.IntervalSeconds
                    });
                }
                assigned[slot].SetEligible(pool, now);
                count += pool.Count;
            }

            int[] free = Enumerable.Range(0, shown.Length).Where(i => assigned[i] == null).ToArray();
            if (!free.SequenceEqual(localPositions))
            {
                localPositions = free;
                local = null;
                if (free.Length > 0)
                {
                    local = new RotationController(new RotationSettings
                    {
                        SlotCount = free.Length, Mode = settings.Mode, DwellSeconds = settings.DwellSeconds,
                        SettleSeconds = settings.SettleSeconds,
                        SlotIntervals = settings.SlotIntervals == null ? null :
                            free.TakeWhile(i => i < settings.SlotIntervals.Length).Select(i => settings.SlotIntervals[i]).ToArray()
                    });
                    local.PagePresented += () => localPagePresented = true;
                }
            }
            if (local != null)
            {
                var eligible = new List<Guid>();
                var positions = new Dictionary<Guid, int>();
                int index = 0;
                foreach (Guid id in roster)
                {
                    if (reserved.Contains(id)) continue;
                    if (canShow(id))
                    {
                        eligible.Add(id);
                        positions[id] = index % free.Length;
                    }
                    index++; // Quiet tables keep their position for Slot by Slot.
                }
                local.SetEligible(eligible, now, id => positions[id]);
                count += eligible.Count;
            }
            bool initial = !shown.Any(id => id.HasValue);
            Publish();
            localPagePresented = false;
            if (initial && count > 0) PagePresented?.Invoke();
            return count;
        }

        public void Tick(double now)
        {
            foreach (var slot in assigned) slot?.Tick(now);
            local?.Tick(now);
            Publish();
            if (localPagePresented) PagePresented?.Invoke();
            localPagePresented = false;
        }

        void Publish()
        {
            int localIndex = 0;
            for (int i = 0; i < shown.Length; i++)
            {
                Guid? id = assigned[i] != null ? assigned[i].Slots[0] : local?.Slots[localIndex++];
                if (shown[i] == id) continue;
                shown[i] = id;
                SlotChanged?.Invoke(i, id);
            }
        }
    }
}
