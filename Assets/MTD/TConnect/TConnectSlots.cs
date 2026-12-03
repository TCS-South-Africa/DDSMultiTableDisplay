using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;

namespace MTD
{
    internal enum ServerSlotType { Fixed, Rotation, Media }

    internal sealed class TConnectSlot
    {
        public ServerSlotType Type;
        public uint IntervalSeconds;
        public Guid[] Tables;

        public bool SameAs(TConnectSlot other) => other != null && Type == other.Type &&
            IntervalSeconds == other.IntervalSeconds && Tables.SequenceEqual(other.Tables);
    }

    internal sealed class TConnectSlots
    {
        sealed class SlotMessage
        {
            public Guid DisplayId { get; set; }
            public int SlotNumber { get; set; }
            [JsonProperty(Required = Required.Always), JsonConverter(typeof(StringEnumConverter))]
            public ServerSlotType Type { get; set; }
            public uint RotationInterval { get; set; }
            public bool IsOverride { get; set; }
            public List<TableEntry> Tables { get; set; }
        }
        sealed class TableEntry { public Guid TableId { get; set; } }

        // One-based wire numbers. Sorted order gives conflicting assignments a deterministic owner.
        public SortedDictionary<int, TConnectSlot> ByNumber { get; private set; } = new SortedDictionary<int, TConnectSlot>();
        public int Version { get; private set; }

        public string Apply(Guid displayId, Dictionary<string, byte[]> values)
        {
            string prefix = MtdTopics.SlotConfigPrefix(displayId);
            var next = new SortedDictionary<int, TConnectSlot>();
            string problem = null;
            foreach (var entry in values)
            {
                if (!entry.Key.StartsWith(prefix, StringComparison.Ordinal)) continue;
                string suffix = entry.Key.Substring(prefix.Length);
                if (!byte.TryParse(suffix, NumberStyles.None, CultureInfo.InvariantCulture, out byte number) ||
                    number == 0 || suffix != number.ToString(CultureInfo.InvariantCulture)) continue;
                if (!MtdJson.TryDeserialize(entry.Value, out SlotMessage message, out _) ||
                    message.DisplayId != displayId || message.SlotNumber != number || message.IsOverride ||
                    !Enum.IsDefined(typeof(ServerSlotType), message.Type) ||
                    (message.Type != ServerSlotType.Media && message.Tables == null))
                {
                    problem = $"Ignored invalid T-Connect configuration for slot {number}.";
                    if (ByNumber.TryGetValue(number, out var previous)) next[number] = previous;
                    continue;
                }
                IEnumerable<TableEntry> entries = message.Tables ?? Enumerable.Empty<TableEntry>();
                if (message.Type == ServerSlotType.Fixed) entries = entries.Take(1);
                next[number] = new TConnectSlot
                {
                    Type = message.Type,
                    IntervalSeconds = message.Type == ServerSlotType.Rotation ? message.RotationInterval : 0,
                    Tables = message.Type == ServerSlotType.Media ? Array.Empty<Guid>() :
                        entries.Where(t => t != null && t.TableId != Guid.Empty).Select(t => t.TableId).Distinct().ToArray()
                };
            }
            if (next.Count != ByNumber.Count || next.Any(p => !ByNumber.TryGetValue(p.Key, out var previous) || !p.Value.SameAs(previous)))
            {
                ByNumber = next;
                Version++;
            }
            return problem;
        }
    }
}
