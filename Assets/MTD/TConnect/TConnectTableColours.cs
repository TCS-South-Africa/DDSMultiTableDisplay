using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace MTD
{
    // Table info is a Core NATS publication. Keep the latest confirmed colour separately from
    // both the DDS snapshot and the operator's editable configuration. Used on Unity's main thread.
    internal sealed class TConnectTableColours
    {
        readonly Dictionary<Guid, Color32> colours = new Dictionary<Guid, Color32>();
        readonly Dictionary<Guid, Color32> lastDds = new Dictionary<Guid, Color32>();
        readonly string path;
        bool dirty;

        public TConnectTableColours(MtdConnectionSettings broker, string folder = MtdConfigurationStore.DefaultFolder)
        {
            int port = broker.Port > 0 ? broker.Port : MtdTopics.DefaultNatsPort;
            string endpoint = MtdJson.Serialize(new[] { broker.Host.Trim().ToLowerInvariant(), port.ToString(System.Globalization.CultureInfo.InvariantCulture),
                broker.UseTls ? "tls" : "plain", broker.Username ?? "" });
            using var hash = SHA256.Create();
            string key = BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(endpoint))).Replace("-", "");
            path = Path.Combine(folder, $"MtdTableColours-{key}.json");
            if (!File.Exists(path)) return;
            try
            {
                if (MtdJson.TryDeserialize(File.ReadAllBytes(path), out Dictionary<Guid, JToken> saved, out string error))
                {
                    foreach (var entry in saved)
                    {
                        // Earlier builds stored only the dashboard hex string for each table.
                        var pair = entry.Value as JObject;
                        var dashboard = pair == null ? entry.Value : pair["Dashboard"];
                        if (!TryReadColour(dashboard, out Color32 colour)) continue;
                        colours[entry.Key] = colour;
                        if (TryReadColour(pair?["Dds"], out Color32 baseline)) lastDds[entry.Key] = baseline;
                    }
                }
                else Debug.LogWarning($"MTD: could not read saved T-Connect table colours: {error}");
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                Debug.LogWarning($"MTD: could not read saved T-Connect table colours: {e.Message}");
            }
        }

        static bool TryReadColour(JToken field, out Color32 colour) =>
            MtdColour.TryParse(field?.Type == JTokenType.String ? (string)field : null, out colour);

        public Color32? Get(Guid id) => colours.TryGetValue(id, out Color32 colour) ? colour : (Color32?)null;

        // DDS repeats its configured colour on every result and heartbeat. Its first valid
        // value establishes a baseline. Only a later change to that value supersedes a dashboard edit.
        public bool ObserveDds(TableSnapshot snapshot, TableChange change, out string problem)
        {
            problem = null;
            if (change == TableChange.None || !snapshot.Colour.HasValue) return false;
            Guid id = snapshot.TableId;
            Color32 colour = snapshot.Colour.Value;
            bool known = lastDds.TryGetValue(id, out Color32 previous);
            bool released = false;
            if (!known || !previous.Equals(colour))
            {
                lastDds[id] = colour;
                if (colours.ContainsKey(id))
                {
                    if (known) released = colours.Remove(id);
                    dirty = true;
                }
            }
            SaveIfDirty(out problem);
            return released;
        }

        // Returns true only if this table's override changed. An explicit null or blank clears it.
        public bool Apply(string subject, byte[] payload, out Guid tableId, out string problem)
        {
            problem = null;
            if (!MtdTopics.TryGetTableInfoId(subject, out tableId) ||
                !MtdJson.TryDeserialize(payload, out JObject info, out _) ||
                !Guid.TryParse(info.GetValue("TableId", StringComparison.OrdinalIgnoreCase)?.ToString(), out Guid id) || id != tableId)
            {
                problem = $"Ignored invalid T-Connect table info on {subject}: expected a matching table GUID.";
                return false;
            }

            JToken field = info.GetValue("ColourSetting", StringComparison.OrdinalIgnoreCase);
            if (field == null) return false; // A table-number-only message leaves the override alone.
            if (field.Type != JTokenType.String && field.Type != JTokenType.Null)
            {
                problem = $"Ignored invalid T-Connect ColourSetting on {subject}.";
                return false;
            }

            string hex = (string)field;
            bool changed;
            if (string.IsNullOrWhiteSpace(hex))
                changed = colours.Remove(id);
            else if (MtdColour.TryParse(hex, out Color32 colour))
            {
                changed = !colours.TryGetValue(id, out Color32 previous) || !previous.Equals(colour);
                colours[id] = colour;
            }
            else
            {
                problem = $"Ignored invalid T-Connect ColourSetting on {subject}.";
                return false;
            }

            dirty |= changed;
            SaveIfDirty(out problem);
            return changed;
        }

        void SaveIfDirty(out string problem)
        {
            problem = null;
            if (!dirty) return;
            try
            {
                var saved = new JObject();
                foreach (var entry in colours)
                {
                    var pair = new JObject { ["Dashboard"] = "#" + ColorUtility.ToHtmlStringRGBA(entry.Value) };
                    if (lastDds.TryGetValue(entry.Key, out Color32 baseline))
                        pair["Dds"] = "#" + ColorUtility.ToHtmlStringRGBA(baseline);
                    saved[entry.Key.ToString("D")] = pair;
                }
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                string temporary = path + ".tmp";
                File.WriteAllText(temporary, MtdJson.Serialize(saved));
                if (File.Exists(path)) File.Replace(temporary, path, null);
                else File.Move(temporary, path);
                dirty = false;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                problem = $"Could not save T-Connect table colours: {e.Message}";
            }
        }
    }
}
