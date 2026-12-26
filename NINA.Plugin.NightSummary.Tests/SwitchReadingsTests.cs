using NINA.Plugin.NightSummary.Data;
using System.Collections.Generic;
using Xunit;

namespace NINA.Plugin.NightSummary.Tests {
    /// <summary>Switch hub readings per frame and the weather stand-ins (#35).</summary>
    public class SwitchReadingsTests {

        private static SwitchSnapshot Snap(params (string name, double value)[] gauges) {
            var s = new SwitchSnapshot();
            foreach (var g in gauges) s.Gauges.Add(new KeyValuePair<string, double>(g.name, g.value));
            return s;
        }

        private static Dictionary<string, double> Gauges(params (string name, double value)[] gauges) =>
            SwitchReadings.ParseGauges(SwitchReadings.Serialize(Snap(gauges)));

        // ── Serialize / parse ────────────────────────────────────────────────

        [Fact]
        public void Serialize_NullOrEmptySnapshot_IsNull() {
            Assert.Null(SwitchReadings.Serialize(null));
            Assert.Null(SwitchReadings.Serialize(new SwitchSnapshot()));
        }

        [Fact]
        public void Serialize_RoundTripsGaugesAndSwitches() {
            var s = Snap(("Temperature", 3.75), ("Humidity", 88));
            s.Switches.Add(new KeyValuePair<string, double>("Dew Heater", 55));
            var json = SwitchReadings.Serialize(s);

            var g = SwitchReadings.ParseGauges(json);
            Assert.Equal(2, g.Count);
            Assert.Equal(3.75, g["Temperature"]);
            Assert.Equal(88, g["Humidity"]);
            Assert.Equal(55, SwitchReadings.ParseSwitches(json)["Dew Heater"]);
        }

        [Fact]
        public void Serialize_DropsBlankNamesAndNonFiniteValues() {
            var g = Gauges(("", 1), ("  ", 2), ("Temp", double.NaN), ("Volts", double.PositiveInfinity), ("Amps", 1.2));
            Assert.Single(g);
            Assert.Equal(1.2, g["Amps"]);
        }

        [Fact]
        public void Serialize_KeepsBothProbesWhenNamesRepeat() {
            var g = Gauges(("Temp", 1), ("Temp", 2), ("temp", 3));
            Assert.Equal(1, g["Temp"]);
            Assert.Equal(2, g["Temp (2)"]);
            Assert.Equal(3, g["temp (3)"]);
        }

        [Fact]
        public void Serialize_IsLocaleInvariant() {
            var prev = System.Globalization.CultureInfo.CurrentCulture;
            try {
                System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
                var json = SwitchReadings.Serialize(Snap(("Temperature", 12.5)));
                Assert.Contains("12.5", json);
                Assert.Equal(12.5, SwitchReadings.ParseGauges(json)["Temperature"]);
            } finally {
                System.Globalization.CultureInfo.CurrentCulture = prev;
            }
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("not json")]
        [InlineData("[1,2]")]
        [InlineData("{\"gauges\":5}")]
        [InlineData("{\"gauges\":{\"Temp\":\"warm\"}}")]
        public void Parse_BadInput_ReturnsEmpty(string? json) {
            Assert.Empty(SwitchReadings.ParseGauges(json));
        }

        [Fact]
        public void Parse_LookupIgnoresCase() {
            var g = Gauges(("Humidity", 70));
            Assert.Equal(70, g["HUMIDITY"]);
        }

        // ── Stand-ins ────────────────────────────────────────────────────────

        [Fact]
        public void StandIn_FillsMissingTempAndHumidity_AndWorksOutDewPoint() {
            var r = new ImageRecord();
            var filled = SwitchReadings.ApplyStandIns(r, Gauges(("Temperature", 10), ("Humidity", 80)), "Temperature", "Humidity");

            Assert.Equal(SwitchStandIn.AmbientTemp | SwitchStandIn.Humidity | SwitchStandIn.DewPoint, filled);
            Assert.Equal(10, r.AmbientTemp);
            Assert.Equal(80, r.Humidity);
            Assert.Equal(6.7, r.DewPoint!.Value, precision: 1);   // Magnus: 10 °C at 80 % is about 6.7 °C
        }

        [Fact]
        public void StandIn_NeverOverwritesWeatherValues() {
            var r = new ImageRecord { AmbientTemp = 5, Humidity = 60, DewPoint = -2 };
            var filled = SwitchReadings.ApplyStandIns(r, Gauges(("Temperature", 10), ("Humidity", 80)), "Temperature", "Humidity");

            Assert.Equal(SwitchStandIn.None, filled);
            Assert.Equal(5, r.AmbientTemp);
            Assert.Equal(60, r.Humidity);
            Assert.Equal(-2, r.DewPoint);
        }

        [Fact]
        public void StandIn_GaugeNameMatchIgnoresCaseAndSpaces() {
            var r = new ImageRecord();
            SwitchReadings.ApplyStandIns(r, Gauges(("Ambient Temp", 7.5)), "  ambient temp ", "");
            Assert.Equal(7.5, r.AmbientTemp);
            Assert.Null(r.Humidity);
            Assert.Null(r.DewPoint);
        }

        [Fact]
        public void StandIn_BlankSettingsOrUnknownGauge_DoNothing() {
            var r = new ImageRecord();
            Assert.Equal(SwitchStandIn.None, SwitchReadings.ApplyStandIns(r, Gauges(("Temperature", 10)), "", null));
            Assert.Equal(SwitchStandIn.None, SwitchReadings.ApplyStandIns(r, Gauges(("Temperature", 10)), "Temp2", "Hum"));
            Assert.Null(r.AmbientTemp);
        }

        [Theory]
        [InlineData(-1)]
        [InlineData(101)]
        public void StandIn_IgnoresHumidityOutsideZeroToHundred(double h) {
            var r = new ImageRecord();
            SwitchReadings.ApplyStandIns(r, Gauges(("Humidity", h)), "", "Humidity");
            Assert.Null(r.Humidity);
        }

        [Fact]
        public void StandIn_HumidityGaugeWithWeatherTemp_StillWorksOutDewPoint() {
            var r = new ImageRecord { AmbientTemp = 10 };
            var filled = SwitchReadings.ApplyStandIns(r, Gauges(("Humidity", 80)), "", "Humidity");
            Assert.Equal(SwitchStandIn.Humidity | SwitchStandIn.DewPoint, filled);
            Assert.Equal(6.7, r.DewPoint!.Value, precision: 1);
        }

        [Fact]
        public void StandIn_NoGauges_DoesNothing() {
            var r = new ImageRecord();
            Assert.Equal(SwitchStandIn.None, SwitchReadings.ApplyStandIns(r, new Dictionary<string, double>(), "Temperature", "Humidity"));
            Assert.Equal(SwitchStandIn.None, SwitchReadings.ApplyStandIns(r, null, "Temperature", "Humidity"));
        }

        // ── Dew point ────────────────────────────────────────────────────────

        [Theory]
        [InlineData(20, 100, 20.0)]
        [InlineData(20, 50, 9.3)]
        [InlineData(0, 80, -3.0)]
        public void DewPoint_MatchesMagnus(double t, double rh, double expected) {
            Assert.Equal(expected, SwitchReadings.DewPoint(t, rh)!.Value, precision: 1);
        }

        [Theory]
        [InlineData(0)]
        [InlineData(-5)]
        [InlineData(120)]
        public void DewPoint_OutOfRangeHumidity_IsNull(double rh) {
            Assert.Null(SwitchReadings.DewPoint(10, rh));
        }

        // ── Options dropdowns ────────────────────────────────────────────────

        [Fact]
        public void GaugeOptions_ListOffThenEveryGaugeWithItsReading() {
            var o = SwitchReadings.GaugeOptions(Gauges(("Temperature", 18), ("Humidity", 27)), "Temperature");
            Assert.Equal(new[] { "", "Temperature", "Humidity" }, o.ConvertAll(x => x.Name));
            Assert.Equal(new[] { "Off", "Temperature (18)", "Humidity (27)" }, o.ConvertAll(x => x.Label));
        }

        [Fact]
        public void GaugeOptions_KeepSavedGaugeWhenHubIsDisconnected() {
            var o = SwitchReadings.GaugeOptions(null, "Temperature");
            Assert.Equal(new[] { "", "Temperature" }, o.ConvertAll(x => x.Name));
            Assert.Equal("Temperature", SwitchReadings.FindOption(o, "Temperature").Name);
        }

        [Fact]
        public void GaugeOptions_NothingSavedAndNoHub_IsOffOnly() {
            var o = SwitchReadings.GaugeOptions(null, "");
            Assert.Single(o);
            Assert.Equal("Off", SwitchReadings.FindOption(o, null).Label);
        }

        [Fact]
        public void SavedGaugeInDifferentCase_SelectsTheHubsEntry() {
            var g = Gauges(("Temperature", 18), ("Humidity", 27));
            var o = SwitchReadings.GaugeOptions(g, " temperature ");
            Assert.Equal(3, o.Count);
            Assert.Equal("Temperature", SwitchReadings.FindOption(o, " temperature ").Name);
        }

        [Fact]
        public void UpdateGaugeOptions_KeepsTheSelectedEntryThroughHubChanges() {
            var list = new System.Collections.ObjectModel.ObservableCollection<SwitchGaugeOption>(
                SwitchReadings.GaugeOptions(null, "humidity"));
            var selected = SwitchReadings.FindOption(list, "humidity");

            SwitchReadings.UpdateGaugeOptions(list, Gauges(("Temperature", 18), ("Humidity", 27)), "humidity");
            Assert.Same(selected, SwitchReadings.FindOption(list, "humidity"));
            Assert.Equal("Humidity (27)", selected.Label);
            Assert.Equal(new[] { "", "Temperature", "Humidity" }, System.Linq.Enumerable.Select(list, x => x.Name));

            SwitchReadings.UpdateGaugeOptions(list, null, "humidity");
            Assert.Same(selected, SwitchReadings.FindOption(list, "humidity"));
            Assert.Equal(2, list.Count);
        }
    }
}
