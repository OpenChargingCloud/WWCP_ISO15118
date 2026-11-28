/*
 * Copyright (c) 2021-2026 GraphDefined GmbH <achim.friedland@graphdefined.com>
 * This file is part of WWCP ISO/IEC 15118 <https://github.com/OpenChargingCloud/WWCP_ISO15118>
 *
 * Licensed under the Affero GPL license, Version 3.0 (the "License");
 * you may not use this file except in compliance with the License.
 * You may obtain a copy of the License at
 *
 *     http://www.gnu.org/licenses/agpl.html
 *
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS,
 * WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 * See the License for the specific language governing permissions and
 * limitations under the License.
 */

using System.Security.Cryptography;

using NUnit.Framework;

using cloud.charging.open.protocols.ISO15118.Metering;
using cloud.charging.open.protocols.ISO15118.Simulation;
using cloud.charging.open.protocols.ISO15118.StateMachines;
using cloud.charging.open.protocols.ISO15118.StateMachines.Iso2;
using cloud.charging.open.protocols.ISO15118.StateMachines.Iso20;

using Iso20Session = cloud.charging.open.protocols.ISO15118_20.CommonMessages.Generated.ChargingSession;

namespace cloud.charging.open.protocols.ISO15118.Tests.StateMachines;

/// <summary>
/// A vehicle that finds the station's reading cannot be right ends the charging, and in ISO 15118-20 says
/// why: <c>EVTerminationCode</c> and <c>EVTerminationExplanation</c> in its <c>SessionStopReq</c>. The
/// station here has a meter that misreads (<see cref="SigningMeter.Scale"/>); its signature still holds,
/// so only the vehicle's own count can catch it.
/// </summary>
[TestFixture]
public class MeteringDeviationTests
{

    /// <summary>5 %, never under 1 Wh: tight enough for the three short iterations of a batteryless
    /// session, which a 10 % misreading crosses at its first reading.</summary>
    private static readonly MeteringDeviationLimit Limit = new(0.05, 1);

    private static SigningMeter Meter(double Scale)
        => new("VAN*M1", ECDsa.Create(ECCurve.NamedCurves.nistP256), TimeProvider.System) { Scale = Scale };


    #region (private static) Run20(Mode, Scale, Battery)

    /// <summary>A whole -20 session against a metered station; both ends as they ended it.</summary>
    private static async Task<(Evcc20Base Vehicle, Secc20Base Station)> Run20(PowerMode    Mode,
                                                                            Double       Scale,
                                                                            EvBattery?   Battery = null)
    {

        var (vehicleEnd, stationEnd) = InMemoryStream.Pair();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        Secc20Base station = Mode == PowerMode.Dc
                                 ? new Secc20Dc(TimeSpan.FromSeconds(60), TimeProvider.System) { InstalledMeter = Meter(Scale) }
                                 : new Secc20Ac(TimeSpan.FromSeconds(60), TimeProvider.System) { InstalledMeter = Meter(Scale) };

        Evcc20Base vehicle = Mode == PowerMode.Dc
                                 ? new Evcc20Dc(vehicleEnd, TimeProvider.System, new NoDelay(), TimeSpan.FromSeconds(5))
                                 : new Evcc20Ac(vehicleEnd, TimeProvider.System, new NoDelay(), TimeSpan.FromSeconds(5));

        vehicle.StopOnMeteringDeviation = Limit;
        vehicle.Battery                 = Battery;
        // Asked to pause at the end, which a stop over the meter overrides: it is not a pause.
        vehicle.StopMode                = Iso20Session.Pause;

        var running = station.RunAsync(stationEnd, timeout.Token);
        await vehicle.RunAsync(timeout.Token);
        vehicleEnd.Dispose();
        await running;

        return (vehicle, station);

    }

    #endregion

    #region (private static) Run2(Mode, Scale)

    /// <summary>A whole -2 session against a metered station; both ends as they ended it.</summary>
    private static async Task<(Evcc2 Vehicle, Secc2 Station)> Run2(PowerMode Mode, Double Scale)
    {

        var (vehicleEnd, stationEnd) = InMemoryStream.Pair();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var station = new Secc2(Mode, TimeSpan.FromSeconds(60), TimeProvider.System) { InstalledMeter = Meter(Scale) };
        var vehicle = new Evcc2(vehicleEnd, Mode, TimeProvider.System, new NoDelay(), TimeSpan.FromSeconds(5)) {
                          StopOnMeteringDeviation = Limit
                      };

        var running = station.RunAsync(stationEnd, timeout.Token);
        await vehicle.RunAsync(timeout.Token);
        vehicleEnd.Dispose();
        await running;

        return (vehicle, station);

    }

    #endregion


    #region AMisreadingMeterEndsTheSessionWithTheReasonOnTheWire(Mode)

    [TestCase(PowerMode.Dc)]
    [TestCase(PowerMode.Ac)]
    public async Task AMisreadingMeterEndsTheSessionWithTheReasonOnTheWire(PowerMode Mode)
    {

        var (vehicle, station) = await Run20(Mode, Scale: 1.10);

        Assert.That(vehicle.MeteringDeviation, Is.Not.Null, "a 10 % misreading against a 5 % limit");
        var deviation = vehicle.MeteringDeviation!;

        Assert.Multiple(() => {

            // Decided on the first reading and acted on once that iteration was finished.
            Assert.That(vehicle.StationReadings.Count,        Is.EqualTo(1));
            Assert.That(deviation.Reading,                    Is.EqualTo(vehicle.StationReadings[0]));
            Assert.That(deviation.Reading.DifferenceWh,       Is.GreaterThan(deviation.LimitWh));

            // What the station received is exactly what the vehicle decided.
            Assert.That(station.EvTerminationCode,            Is.EqualTo(MeteringDeviation.TerminationCode));
            Assert.That(station.EvTerminationExplanation,     Is.EqualTo(deviation.Explanation));
            Assert.That(station.EvTerminationExplanation,     Does.StartWith($"meter {MeteringDeviation.Wh(deviation.Reading.StationNetWh)} Wh, vehicle "));

            // Ended for good: the car's Pause gave way, as it does to a station's Terminate.
            Assert.That(station.IsDone,                       Is.True);
            Assert.That(station.Paused,                       Is.False);

        });

    }

    #endregion

    #region ACorrectMeterLeavesTheSessionAsItAlwaysWas(Mode)

    [TestCase(PowerMode.Dc)]
    [TestCase(PowerMode.Ac)]
    public async Task ACorrectMeterLeavesTheSessionAsItAlwaysWas(PowerMode Mode)
    {

        var (vehicle, station) = await Run20(Mode, Scale: 1.0);

        Assert.Multiple(() => {
            Assert.That(vehicle.MeteringDeviation,        Is.Null);
            Assert.That(vehicle.StationReadings.Count,    Is.EqualTo(3), "all three iterations, each with a reading");
            Assert.That(station.EvTerminationCode,        Is.Null, "no reason is given where there is none");
            Assert.That(station.EvTerminationExplanation, Is.Null);
            Assert.That(station.Paused,                   Is.True, "the car's own Pause stands");
        });

    }

    #endregion

    #region ABatteryStoppedOverTheMeterSaysWhy()

    [Test]
    public async Task ABatteryStoppedOverTheMeterSaysWhy()
    {

        var (vehicle, _) = await Run20(PowerMode.Dc, Scale: 1.10, Battery: new EvBattery(capacityKWh: 60, startSoCPercent: 20));

        Assert.Multiple(() => {
            Assert.That(vehicle.BatteryStop,   Is.EqualTo(ChargeStop.MeteringDeviation));
            Assert.That(vehicle.Battery!.Describe(vehicle.BatteryStop!.Value), Does.Contain("the station's meter strayed too far"));
        });

    }

    #endregion

    #region TheReasonStaysInAMinusTwoVehicle(Mode)

    /// <summary>ISO 15118-2's <c>SessionStopReq</c> has no field for a reason, so the car stops the same
    /// way and keeps the record itself.</summary>
    [TestCase(PowerMode.Dc)]
    [TestCase(PowerMode.Ac)]
    public async Task TheReasonStaysInAMinusTwoVehicle(PowerMode Mode)
    {

        var (vehicle, station) = await Run2(Mode, Scale: 1.10);

        Assert.Multiple(() => {
            Assert.That(vehicle.MeteringDeviation,     Is.Not.Null);
            Assert.That(vehicle.StationReadings.Count, Is.EqualTo(1), "stopped after the iteration that crossed the limit");
            Assert.That(station.Paused,                Is.False, "ended with Terminate");
        });

    }

    [TestCase(PowerMode.Dc)]
    [TestCase(PowerMode.Ac)]
    public async Task ACorrectMeterLeavesAMinusTwoSessionAlone(PowerMode Mode)
    {

        var (vehicle, _) = await Run2(Mode, Scale: 1.0);

        Assert.Multiple(() => {
            Assert.That(vehicle.MeteringDeviation,     Is.Null);
            Assert.That(vehicle.StationReadings.Count, Is.EqualTo(3));
        });

    }

    #endregion


    #region The rule, the text and the meter

    [Test]
    public void TheLimitIsAFractionButNeverLessThanItsFloor()
    {

        var limit = new MeteringDeviationLimit(0.05, 10);

        Assert.Multiple(() => {
            Assert.That(limit.LimitWh(100),          Is.EqualTo(10),  "5 % of 100 Wh is under the floor");
            Assert.That(limit.LimitWh(1000),         Is.EqualTo(50));
            Assert.That(limit.LimitWh(-1000),        Is.EqualTo(50),  "a net figure below zero, in a discharge");
            Assert.That(limit.ExceededBy(1000, 950), Is.False,        "exactly at the limit is within it");
            Assert.That(limit.ExceededBy(1000, 949), Is.True);
            Assert.That(limit.ExceededBy(1000, 1051),Is.True,         "too little counted by the meter as well as too much");
        });

    }

    [TestCase("5",       0.05, MeteringDeviationLimit.DefaultFloorWh)]
    [TestCase("5%",      0.05, MeteringDeviationLimit.DefaultFloorWh)]
    [TestCase("2.5:200", 0.025, 200ul)]
    [TestCase("5%:0",    0.05, 0ul)]
    public void ALimitIsReadFromTheCommandLine(String Text, Double Fraction, UInt64 FloorWh)
    {
        var limit = MeteringDeviationLimit.Parse(Text);
        Assert.Multiple(() => {
            Assert.That(limit.Fraction, Is.EqualTo(Fraction).Within(1e-12));
            Assert.That(limit.FloorWh,  Is.EqualTo(FloorWh));
        });
    }

    [TestCase("0")]
    [TestCase("-5")]
    [TestCase("five")]
    [TestCase("5:-1")]
    [TestCase("5:99999999999999999999999")]
    public void ANonsenseLimitIsRefused(String Text)
        => Assert.That(() => MeteringDeviationLimit.Parse(Text), Throws.InstanceOf<FormatException>());

    /// <summary>The text every port must produce byte for byte, rounding included.</summary>
    [Test]
    public void TheExplanationIsWholeWattHoursRoundedHalfAwayFromZero()
    {

        Assert.Multiple(() => {
            Assert.That(MeteringDeviation.Explain(12400, 11850, 310),
                        Is.EqualTo("meter 12400 Wh, vehicle 11850 Wh, difference 550 Wh, beyond 310 Wh"));
            Assert.That(MeteringDeviation.Wh( 2.5), Is.EqualTo( 3));
            Assert.That(MeteringDeviation.Wh(-2.5), Is.EqualTo(-3));
            Assert.That(MeteringDeviation.Wh( 2.4999), Is.EqualTo(2));
            Assert.That(MeteringDeviation.Wh(-0.4), Is.EqualTo(0));
            Assert.That(MeteringDeviation.Explain(-2001, -1900.5, 10),
                        Is.EqualTo("meter -2001 Wh, vehicle -1901 Wh, difference -101 Wh, beyond 10 Wh"));
        });

    }

    /// <summary>The schema's limits: a URN of at most 80 characters, an explanation of at most 160.</summary>
    [Test]
    public void BothFitTheirSchemaLimitsWhateverTheFigures()
    {

        var huge = MeteringDeviation.Explain(-9.2e15, 9.2e15, 9.2e15);

        Assert.Multiple(() => {
            Assert.That(MeteringDeviation.TerminationCode.Length, Is.LessThanOrEqualTo(80));
            Assert.That(MeteringDeviation.TerminationCode,        Does.StartWith("urn:"));
            Assert.That(huge.Length,                              Is.LessThanOrEqualTo(160), huge);
        });

    }

    [Test]
    public void AMisreadingMeterCarriesItsFractionsRatherThanRoundingThemAway()
    {

        var meter = Meter(1.05);
        for (int i = 0; i < 20; i++)
            meter.Add(37);
        meter.AddDischarged(1000);

        var (charged, discharged, _) = meter.ReadBoth();

        Assert.Multiple(() => {
            Assert.That(charged,    Is.EqualTo(777), "20 x 37 Wh x 1.05 = 777 Wh, where rounding each time would give 760");
            Assert.That(discharged, Is.EqualTo(1050), "both registers misread alike");
        });

    }

    [TestCase(0d)]
    [TestCase(-1d)]
    [TestCase(double.NaN)]
    [TestCase(double.PositiveInfinity)]
    public void AMeterScaleIsAPositiveFactor(Double Scale)
        => Assert.That(() => Meter(Scale), Throws.InstanceOf<ArgumentOutOfRangeException>());

    #endregion

}
