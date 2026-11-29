using System;
using System.Collections.Generic;
using System.Text.Json;

namespace NINA.Plugin.NightSummary.Data {
    /// <summary>
    /// One reading of the connected Switch hub, taken when a frame is saved.
    /// Gauges are the hub's read-only switches, which is where powerboxes report
    /// their sensor probes (temperature, humidity, voltage, current). Switches are
    /// its writable outputs (power ports, dew heater levels).
    /// </summary>
    public class SwitchSnapshot {
        public List<KeyValuePair<string, double>> Gauges   { get; } = new List<KeyValuePair<string, double>>();
        public List<KeyValuePair<string, double>> Switches { get; } = new List<KeyValuePair<string, double>>();
    }

    /// <summary>What <see cref="SwitchReadings.ApplyStandIns"/> filled in on a record.</summary>
    [Flags]
    public enum SwitchStandIn {
        None        = 0,
        AmbientTemp = 1,
        Humidity    = 2,
        DewPoint    = 4,
    }

    /// <summary>
    /// Switch hub readings per frame (issue #35). Stored as JSON in Images.SwitchValues:
    /// <c>{"gauges":{"Temperature":12.3,"Humidity":65},"switches":{"Dew Heater":40}}</c>.
    /// ASCOM switches carry no units, so values are stored exactly as the driver
    /// reports them and the names are kept verbatim for the user to pick from.
    /// </summary>
    public static class SwitchReadings {
        public const string GaugesKey   = "gauges";
        public const string SwitchesKey = "switches";

        /// <summary>
        /// JSON for one snapshot, or null when there is nothing to store (no hub,
        /// or a hub with no readable values).
        /// </summary>
        public static string Serialize(SwitchSnapshot snapshot) {
            if (snapshot == null) return null;
            var gauges   = Clean(snapshot.Gauges);
            var switches = Clean(snapshot.Switches);
            if (gauges.Count == 0 && switches.Count == 0) return null;

            var obj = new Dictionary<string, Dictionary<string, double>>();
            if (gauges.Count   > 0) obj[GaugesKey]   = gauges;
            if (switches.Count > 0) obj[SwitchesKey] = switches;
            return JsonSerializer.Serialize(obj);
        }

        public static Dictionary<string, double> ParseGauges(string json)   => ParseSection(json, GaugesKey);
        public static Dictionary<string, double> ParseSwitches(string json) => ParseSection(json, SwitchesKey);

        /// <summary>
        /// Fills AmbientTemp and Humidity from the chosen gauges when the weather
        /// source did not report them, and works out DewPoint when a gauge supplied
        /// either input and no dew point was reported. Never overwrites a value the
        /// weather source provided.
        /// </summary>
        public static SwitchStandIn ApplyStandIns(ImageRecord record, IReadOnlyDictionary<string, double> gauges,
                                                  string ambientTempGauge, string humidityGauge) {
            if (record == null || gauges == null || gauges.Count == 0) return SwitchStandIn.None;
            var filled = SwitchStandIn.None;

            if (!record.AmbientTemp.HasValue && TryFind(gauges, ambientTempGauge, out var t)) {
                record.AmbientTemp = t;
                filled |= SwitchStandIn.AmbientTemp;
            }
            if (!record.Humidity.HasValue && TryFind(gauges, humidityGauge, out var h) && h >= 0 && h <= 100) {
                record.Humidity = h;
                filled |= SwitchStandIn.Humidity;
            }
            if (filled != SwitchStandIn.None && !record.DewPoint.HasValue
                && record.AmbientTemp.HasValue && record.Humidity.HasValue) {
                var dp = DewPoint(record.AmbientTemp.Value, record.Humidity.Value);
                if (dp.HasValue) {
                    record.DewPoint = dp;
                    filled |= SwitchStandIn.DewPoint;
                }
            }
            return filled;
        }

        /// <summary>Magnus-formula dew point in °C; null when humidity is 0 or out of range.</summary>
        public static double? DewPoint(double tempC, double relativeHumidity) {
            if (relativeHumidity <= 0 || relativeHumidity > 100 || double.IsNaN(tempC)) return null;
            const double a = 17.62, b = 243.12;
            double gamma = Math.Log(relativeHumidity / 100.0) + a * tempC / (b + tempC);
            return Math.Round(b * gamma / (a - gamma), 2);
        }

        /// <summary>Gauge lookup by name, ignoring case and surrounding spaces.</summary>
        public static bool TryFind(IReadOnlyDictionary<string, double> gauges, string name, out double value) {
            value = 0;
            if (gauges == null || string.IsNullOrWhiteSpace(name)) return false;
            var wanted = name.Trim();
            foreach (var kv in gauges) {
                if (string.Equals(kv.Key.Trim(), wanted, StringComparison.OrdinalIgnoreCase)) {
                    value = kv.Value;
                    return true;
                }
            }
            return false;
        }

        // Drops blank names and non-finite values; a repeated name gets " (2)", " (3)"
        // so two probes the driver happens to name alike are both kept.
        private static Dictionary<string, double> Clean(IEnumerable<KeyValuePair<string, double>> items) {
            var result = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            if (items == null) return result;
            foreach (var kv in items) {
                var name = kv.Key?.Trim();
                if (string.IsNullOrEmpty(name) || double.IsNaN(kv.Value) || double.IsInfinity(kv.Value)) continue;
                var key = name;
                for (int n = 2; result.ContainsKey(key); n++) key = $"{name} ({n})";
                result[key] = kv.Value;
            }
            return result;
        }

        private static Dictionary<string, double> ParseSection(string json, string section) {
            var result = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(json)) return result;
            try {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind != JsonValueKind.Object) return result;
                if (!doc.RootElement.TryGetProperty(section, out var el) || el.ValueKind != JsonValueKind.Object) return result;
                foreach (var p in el.EnumerateObject()) {
                    if (p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetDouble(out var v)) result[p.Name] = v;
                }
            } catch (JsonException) {
                // A damaged value reads as "no readings"; the frame row itself is fine.
            }
            return result;
        }
    }
}
