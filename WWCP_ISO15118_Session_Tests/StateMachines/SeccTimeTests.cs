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

using cloud.charging.open.protocols.ISO15118.EXI.Dispatch;
using cloud.charging.open.protocols.ISO15118.Metering;
using cloud.charging.open.protocols.ISO15118.Session;
using cloud.charging.open.protocols.ISO15118.StateMachines.Iso20;
using cloud.charging.open.protocols.ISO15118.Timing;
using cloud.charging.open.protocols.ISO15118_20.CommonMessages.Generated;

using Dc20 = cloud.charging.open.protocols.ISO15118_20.DC.Generated;

namespace cloud.charging.open.protocols.ISO15118.Tests.StateMachines;

/// <summary>
/// The unit of -20's time stamps: microseconds in every message header, in both directions and always
/// increasing ([V2G20-1534], [V2G20-1537]), and in the meter reading. And what our car makes of a station
/// that stamps seconds, as several do.
/// </summary>
/// <remarks>
/// Until 2026-12-30 both our roles sent and read seconds, and every test here had seconds on both ends, so
/// none noticed. EVerest 2026.10.x sends microseconds; our car turned them into a <c>TimeAnchor</c> that did
/// not fit in 64 bits.
/// </remarks>
[TestFixture]
public class SeccTimeTests
{

    /// <summary>2026-01-01T00:00:00Z.</summary>
    private const UInt64 Seconds      = 1_767_225_600;

    /// <summary>A moment between two seconds.</summary>
    private const UInt64 Microseconds = Seconds * 1_000_000 + 700_123;

    private sealed class FrozenClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks((Int64) Microseconds * 10);
    }

    #region (private class) Watched(StampsSeconds, Clock)

    /// <summary>Our station, noting every stamp of either side, and stamping seconds itself when told to.</summary>
    private sealed class Watched(Boolean StampsSeconds, TimeProvider Clock) : Secc20Dc(TimeSpan.FromSeconds(60), Clock)
    {

        public List<UInt64>              CarStamps      { get; } = [];
        public List<UInt64>              StationStamps  { get; } = [];
        public List<Dc20.MeterInfoType>  MeterReadings  { get; } = [];
        public PowerDeliveryReq?         PowerOn        { get; private set; }

        public override (MessageSet Set, object Response) Handle(MessageSet Set, object Request)
        {

            CarStamps.Add(StampOf(Request));

            if (Request is PowerDeliveryReq { ChargeProgress: ChargeProgress.Start } start)
                PowerOn = start;

            var (set, response) = base.Handle(Set, Request);

            StationStamps.Add(StampOf(response));

            if (response is Dc20.DC_ChargeLoopRes { MeterInfo: { } reading })
                MeterReadings.Add(reading);

            return (set, StampsSeconds ? InSeconds(response) : response);

        }

        private static UInt64 StampOf(object Message) => Message switch {
            V2GMessageType      common => common.Header.TimeStamp,
            Dc20.V2GMessageType dc     => dc.    Header.TimeStamp,
            _                          => throw new InvalidOperationException(Message.GetType().Name)
        };

        private static object InSeconds(object Response) => Response switch {
            V2GResponseType      common => common with { Header = common.Header with { TimeStamp = common.Header.TimeStamp / 1_000_000 } },
            Dc20.V2GResponseType dc     => dc     with { Header = dc.    Header with { TimeStamp = dc.    Header.TimeStamp / 1_000_000 } },
            _                           => Response
        };

    }

    #endregion

    #region (private static) Run(StampsSeconds = false, Meter = null)

    private static async Task<(Watched Station, Evcc20Dc Vehicle)> Run(Boolean StampsSeconds = false, SigningMeter? Meter = null)
    {

        var clock                    = new FrozenClock();
        var (vehicleEnd, stationEnd) = InMemoryStream.Pair();
        using var timeout            = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var station = new Watched(StampsSeconds, clock) { InstalledMeter = Meter };
        var vehicle = new Evcc20Dc(vehicleEnd, clock, new NoDelay(), TimeSpan.FromSeconds(5)) { RequestMeterInfo = Meter is not null };
        var running = station.RunAsync(stationEnd, timeout.Token);

        await vehicle.RunAsync(timeout.Token);
        vehicleEnd.Dispose();
        await running;

        return (station, vehicle);

    }

    #endregion


    #region EveryHeaderIsInMicroseconds_AndLaterThanTheOneBefore()

    /// <summary>With a clock that stands still, so only our own counting makes them increase.</summary>
    [Test]
    public async Task EveryHeaderIsInMicroseconds_AndLaterThanTheOneBefore()
    {

        var (station, _) = await Run();

        foreach (var stamps in new[] { station.CarStamps, station.StationStamps })
        {
            Assert.That(stamps,    Has.Count.GreaterThan(10));
            Assert.That(stamps[0], Is.EqualTo(Microseconds));
            Assert.That(stamps.Zip(stamps.Skip(1)).All(pair => pair.Second > pair.First), Is.True, "[V2G20-1537]");
        }

    }

    #endregion

    #region TheProfileIsAnchoredNow(StampsSeconds)

    /// <summary>The live finding: the anchor has to be the present, whichever unit the station stamps in.</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task TheProfileIsAnchoredNow(Boolean StampsSeconds)
    {

        var (station, vehicle) = await Run(StampsSeconds);
        var profile            = station.PowerOn!.EVPowerProfile!;

        Assert.Multiple(() => {
            Assert.That(profile.TimeAnchor,                 Is.EqualTo(Seconds * 1_000_000), "whole seconds, written in microseconds");
            Assert.That(profile.EVPowerProfileEntries.EVPowerProfileEntry.Single().Power.Value, Is.Not.Zero, "inside the offered slot");
            Assert.That(vehicle.SeccTimeStamp / 1_000_000,  Is.EqualTo(Seconds));
        });

    }

    #endregion

    #region TheClockComparisonKnowsHowFinelyTheStationStamps(StampsSeconds, HalfWidth)

    [TestCase(false, 0.0000005)]
    [TestCase(true,  0.5)]
    public async Task TheClockComparisonKnowsHowFinelyTheStationStamps(Boolean StampsSeconds, Double HalfWidth)
    {

        var (_, vehicle) = await Run(StampsSeconds);
        var last         = vehicle.StationClock.Last!.Value;

        Assert.Multiple(() => {
            Assert.That(vehicle.StationClock.Unreadable, Is.Zero);
            Assert.That(vehicle.StationClock.Samples,    Is.EqualTo(vehicle.Exchanges));
            Assert.That(last.Uncertainty.TotalSeconds,   Is.EqualTo(HalfWidth).Within(0.0000002));
            Assert.That(last.Offset.TotalSeconds,        Is.EqualTo(0).Within(0.5));
        });

    }

    #endregion

    #region TheMeterIsReadInMicroseconds_AndSignedThatWay()

    [Test]
    public async Task TheMeterIsReadInMicroseconds_AndSignedThatWay()
    {

        using var key          = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var meter              = new SigningMeter("VAN*M1", key, new FrozenClock());
        var (station, vehicle) = await Run(Meter: meter);
        var reading            = station.MeterReadings.Last();

        Assert.Multiple(() => {
            Assert.That(reading.MeterTimestamp,                     Is.EqualTo(Microseconds));
            Assert.That(SigningMeter.Verify(key, 20, vehicle.SessionId, reading.MeterID, reading.ChargedEnergyReadingWh,
                                            (Int64) reading.MeterTimestamp!.Value, reading.MeterSignature!), Is.True);
            Assert.That(vehicle.StationReadings.Last().MeterTime,   Is.EqualTo(new FrozenClock().GetUtcNow()));
        });

    }

    #endregion

    #region AStampIsReadInTheUnitItMakesSenseIn(...)

    [TestCase(Microseconds,              Microseconds,            1L,         TestName = "microseconds")]
    [TestCase(Seconds,                   Seconds * 1_000_000,     1_000_000L, TestName = "seconds")]
    [TestCase(Seconds + 3_600,           (Seconds + 3_600) * 1_000_000, 1_000_000L, TestName = "seconds, an hour ahead")]
    [TestCase(1_800_000_000UL,           1_800_000_000UL,         1L,         TestName = "half an hour since the station started")]
    [TestCase(0UL,                       0UL,                     1L,         TestName = "no clock at all")]
    [TestCase(UInt64.MaxValue,           UInt64.MaxValue,         1L,         TestName = "no time at all")]
    public void AStampIsReadInTheUnitItMakesSenseIn(UInt64 Stamp, UInt64 Expected, Int64 Resolution)
    {
        Assert.That(SeccTime.Read(Stamp, Microseconds), Is.EqualTo((Expected, TimeSpan.FromMicroseconds(Resolution))));
    }

    #endregion

    #region ACarWithoutAClockTakesTheStampAsTheStandardHasIt()

    [Test]
    public void ACarWithoutAClockTakesTheStampAsTheStandardHasIt()
    {
        Assert.That(SeccTime.Read(100, 0).Microseconds, Is.EqualTo(100));
    }

    #endregion

}
