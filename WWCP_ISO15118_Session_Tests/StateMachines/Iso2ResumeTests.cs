/*
 * Copyright (c) 2021-2027 GraphDefined GmbH <achim.friedland@graphdefined.com>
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

using NUnit.Framework;

using cloud.charging.open.protocols.ISO15118_2;
using cloud.charging.open.protocols.ISO15118_2.Generated;
using cloud.charging.open.protocols.ISO15118.Session;
using cloud.charging.open.protocols.ISO15118.StateMachines;
using cloud.charging.open.protocols.ISO15118.StateMachines.Iso2;

namespace cloud.charging.open.protocols.ISO15118.Tests.StateMachines;

/// <summary>
/// What a -2 station provides again when a paused session is resumed ([V2G2-741]): the payment option the
/// car had selected and no other, and the schedule it had chosen, shorter by the time that has passed.
/// </summary>
/// <remarks>
/// Until 2026-12-29 the station knew only the id of the paused session and offered the returning car what it
/// offers every car. Both EVerest stations offered the one option only, which is how it was noticed.
/// </remarks>
[TestFixture]
public class Iso2ResumeTests
{

    #region Data and helpers

    private static readonly DateTimeOffset PlugIn = new (2026, 12, 29, 12, 0, 0, TimeSpan.Zero);

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = PlugIn;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static Secc2 Station(Clock clock, ResumableSession? paused = null)
    {
        var station = new Secc2(PowerMode.Ac, TimeSpan.FromSeconds(60), clock);
        station.OfferResume(paused);
        return station;
    }

    private static T Ask<T>(Secc2 station, BodyBaseType request, Byte[]? sessionId = null)
        where T : BodyBaseType

        => (T) station.Handle(new V2G_Message(new MessageHeaderType(sessionId ?? station.SessionId, Notification: null, Signature: null),
                                              new BodyType(request))).Body.BodyElement!;

    private static SessionSetupResType Setup(Secc2 station, Byte[]? sessionId = null)
        => Ask<SessionSetupResType>(station, new SessionSetupReqType([0xAB, 0xCD, 0xEF, 0x01, 0x02, 0x03]), sessionId);

    private static IReadOnlyList<PaymentOption> OfferedOptions(Secc2 station)
        => Ask<ServiceDiscoveryResType>(station, new ServiceDiscoveryReqType(ServiceScope: null, ServiceCategory: null))
               .PaymentOptionList.PaymentOption;

    private static ResponseCode Select(Secc2 station, PaymentOption option)
        => Ask<PaymentServiceSelectionResType>(station, new PaymentServiceSelectionReqType(
                                                            option,
                                                            new SelectedServiceListType([ new SelectedServiceType(1, ParameterSetID: null) ])))
               .ResponseCode;

    private static IReadOnlyList<SAScheduleTupleType> OfferedTuples(Secc2 station)
        => ((SAScheduleListType) Ask<ChargeParameterDiscoveryResType>(station, new ChargeParameterDiscoveryReqType(
                                     MaxEntriesSAScheduleTuple: null,
                                     EnergyTransferMode.AC_three_phase_core,
                                     new AC_EVChargeParameterType(DepartureTime: null,
                                                                  PhysicalValue.Of(20_000, UnitSymbol.Wh),
                                                                  PhysicalValue.Of(   230, UnitSymbol.V),
                                                                  PhysicalValue.Of(    32, UnitSymbol.A),
                                                                  PhysicalValue.Of(     6, UnitSymbol.A)))).SASchedules!)
               .SAScheduleTuple;

    /// <summary>From the opening up to the schedule offer, paying by EIM.</summary>
    private static IReadOnlyList<SAScheduleTupleType> TuplesFromTheStart(Secc2 station, Byte[]? sessionId = null)
    {
        Setup(station, sessionId);
        OfferedOptions(station);
        Assert.That(Select(station, PaymentOption.ExternalPayment), Is.EqualTo(ResponseCode.OK));
        Ask<AuthorizationResType>(station, new AuthorizationReqType(Id: null, GenChallenge: null));
        return OfferedTuples(station);
    }

    /// <summary>Choose a tuple, charge nothing, pause.</summary>
    private static ResumableSession Pause(Secc2 station, Byte tuple = 1)
    {
        Ask<PowerDeliveryResType>(station, new PowerDeliveryReqType(ChargeProgress.Start, tuple, ChargingProfile: null, EVPowerDeliveryParameter: null));
        Ask<PowerDeliveryResType>(station, new PowerDeliveryReqType(ChargeProgress.Stop,  tuple, ChargingProfile: null, EVPowerDeliveryParameter: null));
        Ask<SessionStopResType>  (station, new SessionStopReqType(ChargingSession.Pause));
        return station.PausedSession!;
    }

    /// <summary>A session that got its schedule at <see cref="PlugIn"/> and paused at once.</summary>
    private static ResumableSession PausedSession(Clock clock)
    {
        var station = Station(clock);
        TuplesFromTheStart(station);
        return Pause(station);
    }

    private static (UInt32 Start, UInt32? Duration)[] Limits(SAScheduleTupleType tuple)
        => [.. tuple.PMaxSchedule.PMaxScheduleEntry.Select(entry => Of(entry.TimeInterval))];

    private static (UInt32 Start, UInt32? Duration)[] Prices(SAScheduleTupleType tuple)
        => [.. tuple.SalesTariff!.SalesTariffEntry.Select(entry => Of(entry.TimeInterval))];

    private static (UInt32, UInt32?) Of(IntervalType interval)
    {
        var relative = (RelativeTimeIntervalType) interval;
        return (relative.Start, relative.Duration);
    }

    private static PMaxScheduleEntryType Limit(UInt32 start, UInt32? duration, Int32 watts)
        => new (new RelativeTimeIntervalType(start, duration), PhysicalValue.Of(watts, UnitSymbol.W));

    private static SalesTariffEntryType Price(UInt32 start, UInt32? duration, Byte level)
        => new (new RelativeTimeIntervalType(start, duration), level, []);

    /// <summary>Two tuples of an hour: a flat one, and one in two steps with a price for each.</summary>
    private static Iso2ResumeTerms TwoTuples(Byte selected)
        => new (PaymentOption.ExternalPayment,
                new SAScheduleListType([
                    new SAScheduleTupleType(1, new PMaxScheduleType([ Limit(0, 1800, 11_040) ]), SalesTariff: null),
                    new SAScheduleTupleType(2, new PMaxScheduleType([ Limit(0, 1800, 7_360), Limit(1800, 1800, 22_080) ]),
                                            new SalesTariffType("t2", 2, "two steps", 3, [ Price(0, null, 1), Price(1800, null, 2) ]))
                ]),
                selected,
                PlugIn);

    #endregion


    #region The payment option

    [Test]
    public void OnlyTheOptionThePausedSessionHadIsOffered([Values] PaymentOption option)
    {

        var id      = new Byte[] { 1, 2, 3, 4, 5, 6, 7, 8 };
        var station = Station(new Clock(), new ResumableSession(id, null, 0, Iso2Terms: TwoTuples(1) with { PaymentOption = option }));

        Assert.That(Setup(station, id).ResponseCode, Is.EqualTo(ResponseCode.OK_OldSessionJoined));
        Assert.That(OfferedOptions(station),         Is.EqualTo(new[] { option }));

    }

    [Test]
    public void ThePausedSessionHandsOverWhatWasSelected()
    {

        var paused = PausedSession(new Clock());

        Assert.Multiple(() => {
            Assert.That(paused.Iso2Terms!.PaymentOption,   Is.EqualTo(PaymentOption.ExternalPayment));
            Assert.That(paused.Iso2Terms!.SelectedTupleId, Is.EqualTo(1));
            Assert.That(paused.Iso2Terms!.OfferedAt,       Is.EqualTo(PlugIn));
        });

    }

    [Test]
    public void TheOtherOptionIsRefusedAndTheCarMayCorrectItself()
    {

        var clock   = new Clock();
        var paused  = PausedSession(clock);
        var station = Station(clock, paused);

        Setup(station, paused.SessionId);
        OfferedOptions(station);

        Assert.That(Select(station, PaymentOption.Contract),        Is.EqualTo(ResponseCode.FAILED_PaymentSelectionInvalid));
        Assert.That(Select(station, PaymentOption.ExternalPayment), Is.EqualTo(ResponseCode.OK));

    }

    #endregion

    #region The schedule

    [Test]
    public void TheScheduleIsShorterByTheTimeThatHasPassed()
    {

        var clock  = new Clock();
        var paused = PausedSession(clock);

        clock.Now += TimeSpan.FromSeconds(600.9);
        var tuple = TuplesFromTheStart(Station(clock, paused), paused.SessionId).Single();

        Assert.Multiple(() => {
            Assert.That(tuple.SAScheduleTupleID, Is.EqualTo(1));
            Assert.That(Limits(tuple),           Is.EqualTo(new (UInt32, UInt32?)[] { (0, 3000) }));
            Assert.That(tuple.PMaxSchedule.PMaxScheduleEntry[0].PMax.ToDecimal(), Is.EqualTo(11_040m));
        });

    }

    /// <summary>The second pause counts from the second offer, so nothing is taken off twice.</summary>
    [Test]
    public void ASecondPauseGoesOnFromTheFirst()
    {

        var clock = new Clock();
        var first = PausedSession(clock);

        clock.Now += TimeSpan.FromMinutes(10);
        var station = Station(clock, first);
        TuplesFromTheStart(station, first.SessionId);
        var second  = Pause(station);

        clock.Now += TimeSpan.FromMinutes(20);
        var tuple = TuplesFromTheStart(Station(clock, second), second.SessionId).Single();

        Assert.That(Limits(tuple), Is.EqualTo(new (UInt32, UInt32?)[] { (0, 1800) }));

    }

    [Test]
    public void EachLimitAndPriceKeepsItsMoment()
    {

        var tuple = TwoTuples(2).RemainingAt(PlugIn.AddSeconds(600))!.SAScheduleTuple.Single(t => t.SAScheduleTupleID == 2);

        Assert.Multiple(() => {
            Assert.That(Limits(tuple), Is.EqualTo(new (UInt32, UInt32?)[] { (0, 1200), (1200, 1800) }));
            Assert.That(Prices(tuple), Is.EqualTo(new (UInt32, UInt32?)[] { (0, null), (1200, null) }));
        });

    }

    [Test]
    public void WhatIsOverIsDropped()
    {

        // Exactly at the step: the first half is over, and so is the whole of tuple 1.
        var left  = TwoTuples(2).RemainingAt(PlugIn.AddSeconds(1800))!;
        var tuple = left.SAScheduleTuple.Single();

        Assert.Multiple(() => {
            Assert.That(tuple.SAScheduleTupleID, Is.EqualTo(2));
            Assert.That(Limits(tuple),           Is.EqualTo(new (UInt32, UInt32?)[] { (0, 1800) }));
            Assert.That(Prices(tuple),           Is.EqualTo(new (UInt32, UInt32?)[] { (0, null) }));
            Assert.That(tuple.SalesTariff!.SalesTariffEntry[0].EPriceLevel, Is.EqualTo(2));
        });

    }

    /// <summary>The other tuple would still apply, but not the one the car had chosen.</summary>
    [Test]
    public void NothingIsLeftWhenTheChosenTupleIsOver()
        => Assert.That(TwoTuples(1).RemainingAt(PlugIn.AddSeconds(1800)), Is.Null);

    [Test]
    public void AClockSetBackDoesNotLengthenTheSchedule()
        => Assert.That(Limits(TwoTuples(1).RemainingAt(PlugIn.AddHours(-1))!.SAScheduleTuple[0]),
                       Is.EqualTo(new (UInt32, UInt32?)[] { (0, 1800) }));

    [Test]
    public void AfterTheWholeScheduleTheStationMakesANewOffer()
    {

        var clock  = new Clock();
        var paused = PausedSession(clock);

        clock.Now += TimeSpan.FromHours(1);
        var tuple = TuplesFromTheStart(Station(clock, paused), paused.SessionId).Single();

        Assert.That(Limits(tuple), Is.EqualTo(new (UInt32, UInt32?)[] { (0, 3600) }));

    }

    /// <summary>[V2G2-755]: a station that wants something else renegotiates, so only the first offer of the
    /// resumed session is bound to the one before the pause.</summary>
    [Test]
    public void ARenegotiationGetsANewOffer()
    {

        var clock   = new Clock();
        var paused  = PausedSession(clock);

        clock.Now  += TimeSpan.FromMinutes(10);
        var station = Station(clock, paused);
        TuplesFromTheStart(station, paused.SessionId);

        Ask<PowerDeliveryResType>(station, new PowerDeliveryReqType(ChargeProgress.Start,       1, ChargingProfile: null, EVPowerDeliveryParameter: null));
        Ask<PowerDeliveryResType>(station, new PowerDeliveryReqType(ChargeProgress.Renegotiate, 1, ChargingProfile: null, EVPowerDeliveryParameter: null));

        Assert.That(Limits(OfferedTuples(station).Single()), Is.EqualTo(new (UInt32, UInt32?)[] { (0, 3600) }));

    }

    #endregion

    #region Controls

    /// <summary>A caller that kept the id alone gets what it always got.</summary>
    [Test]
    public void WithTheIdAloneEverythingIsOffered()
    {

        var clock  = new Clock();
        var paused = PausedSession(clock);

        clock.Now += TimeSpan.FromMinutes(10);
        var station = Station(clock, new ResumableSession(paused.SessionId, null, 0));

        Assert.That(Setup(station, paused.SessionId).ResponseCode, Is.EqualTo(ResponseCode.OK_OldSessionJoined));
        Assert.That(OfferedOptions(station),                       Has.Count.EqualTo(2));

    }

    /// <summary>The next car must not inherit what the paused one had selected.</summary>
    [Test]
    public void AnotherCarIsOfferedEverything()
    {

        var clock   = new Clock();
        var station = Station(clock, PausedSession(clock));
        clock.Now  += TimeSpan.FromMinutes(10);

        Assert.That(Setup(station).ResponseCode, Is.EqualTo(ResponseCode.OK_NewSessionEstablished));
        Assert.That(OfferedOptions(station),     Is.EquivalentTo(new[] { PaymentOption.Contract, PaymentOption.ExternalPayment }));

        var other = Station(clock, PausedSession(new Clock()));
        Assert.That(Limits(TuplesFromTheStart(other).Single()), Is.EqualTo(new (UInt32, UInt32?)[] { (0, 3600) }));

    }

    [Test]
    public void ASessionThatEndedHandsOverNothing()
    {

        var station = Station(new Clock());
        TuplesFromTheStart(station);

        Assert.That(station.PausedSession, Is.Null);

    }

    #endregion

    #region The car

    /// <summary>A car without a contract at a station that offers only <c>Contract</c>: it says so and stops,
    /// where it used to select external payment all the same.</summary>
    [Test]
    public void ACarSelectsNothingThatIsNotOffered()
    {

        var id      = new Byte[] { 1, 2, 3, 4, 5, 6, 7, 8 };
        var station = Station(new Clock(), new ResumableSession(id, null, 0, Iso2Terms: TwoTuples(1) with { PaymentOption = PaymentOption.Contract }));

        var (carEnd, stationEnd) = InMemoryStream.Pair();
        using var timeout        = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var running              = station.RunAsync(stationEnd, timeout.Token);

        var car = new Evcc2(carEnd, PowerMode.Ac, TimeProvider.System, new NoDelay(), TimeSpan.FromSeconds(5)) { ResumeSessionId = id };

        Assert.That(async () => await car.RunAsync(timeout.Token),
                    Throws.TypeOf<SessionAborted>().With.Message.Contains("offered: Contract").And.Message.Contains("no contract"));

        // SessionSetupReq and ServiceDiscoveryReq, and no selection.
        Assert.That(((InMemoryStream) carEnd).Written, Has.Count.EqualTo(2));

        carEnd.Dispose();
        Assert.That(async () => await running, Throws.Exception, "the station sees the connection close");

    }

    #endregion

}
