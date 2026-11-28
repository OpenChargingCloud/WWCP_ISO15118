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

using cloud.charging.open.protocols.ISO15118.Session;
using cloud.charging.open.protocols.ISO15118.Timing;
using cloud.charging.open.protocols.ISO15118.EXI.Dispatch;

using Dc20         = cloud.charging.open.protocols.ISO15118_20.DC.Generated;
using Dc20Rational = cloud.charging.open.protocols.ISO15118_20.DC.RationalNumber;

namespace cloud.charging.open.protocols.ISO15118.StateMachines.Iso20
{
    /// <summary>EVCC-side DC hooks: charge-parameter discovery, CableCheck+PreCharge, one DC charge-loop iteration, WeldingDetection.</summary>
    public class Evcc20Dc(Stream stream, TimeProvider clock, IAsyncDelay pollDelay, TimeSpan perMessageTimeout)
        : Evcc20Base(stream, clock, pollDelay, perMessageTimeout)
    {
        // NOTE: uses the base class's PollDelay accessor, not the pollDelay parameter above directly,
        // to avoid capturing it twice (once here, once in the base primary constructor).
        private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(50);

        protected override PowerMode EnergyMode => PowerMode.Dc;

        /// <summary>The envelope this vehicle declares at DC_ChargeParameterDiscovery. Virtual so the MCS
        /// profile can raise it to megawatt scale without duplicating the whole discovery handler — the
        /// EV-side mirror of <c>Secc20Dc.MaxPower</c> and friends (see <see cref="Evcc20Mcs"/>).</summary>
        protected virtual Dc20.RationalNumberType MaxPower   => Rat(5_000, exponent: 1);   //  50 kW
        protected virtual Dc20.RationalNumberType MaxCurrent => Rat(200);                  // 200 A
        protected virtual Dc20.RationalNumberType MaxVoltage => Rat(500);                  // 500 V
        protected virtual Dc20.RationalNumberType MinVoltage => Rat(50);

        /// <summary>What the battery asks for inside a <b>Dynamic</b> charge loop — separate from the
        /// envelope above on purpose: DC declares 200 A at discovery and then asks for 125 A of it, which
        /// is a live request and not a second declaration of the same limit. The loop's maximum voltage is
        /// <see cref="MaxVoltage"/> itself; a vehicle never asks above what it declared it can take.</summary>
        /// <remarks>
        /// <c>--power</c> lands in the loop and not in the envelope above: it is what the car <em>asks</em>
        /// for, which is the honest place for it, while the envelope stays what the vehicle can take at all
        /// — a car does not shrink its hardware because the driver wanted 9 kW today. The other three modes
        /// make the same split where they can; -2 AC cannot, and says so (<c>Evcc2.AcRequestedPowerW</c>). The
        /// station is still free to deliver less, and the battery fills with what the meter counted.
        /// </remarks>
        protected virtual Dc20.RationalNumberType LoopMaxPower
            => Battery is { RequestedPowerW: > 0 } b ? Watts(b.RequestedPowerW * b.PowerFactor) : Rat(50, exponent: 3);  // 50 kW

        protected virtual Dc20.RationalNumberType LoopMaxCurrent
            // At the loop's own nominal 400 V, so the two requests describe one operating point rather
            // than two unrelated ceilings. Capped by what the vehicle declared it can take.
            => Battery is { RequestedPowerW: > 0 } b
                   ? Rat((short) Math.Min(125, Math.Max(1, Math.Round(b.RequestedPowerW / LoopNominalVolts))))
                   : Rat(125);                                                                   // 125 A

        /// <summary>The voltage the loop operates at, and the one it reports as EVPresentVoltage. The
        /// current requests below are derived at this voltage so that a power and a current describe one
        /// operating point.</summary>
        protected const short LoopNominalVolts = 400;

        /// <summary>
        /// What a <b>Scheduled</b> loop asks for. This is the default control mode, so it is where
        /// <c>--power</c> has to land to be felt at all — the Dynamic arms state limits and let the station
        /// choose, Scheduled names the setpoint itself.
        /// </summary>
        /// <remarks>
        /// Scaled by the battery's taper: above the knee the car asks for progressively less, which is
        /// what makes the last fifth take as long as it does on a real pack. Our own station serves this
        /// setpoint, so a loopback session shows the curve rather than a straight line.
        /// </remarks>
        protected virtual Dc20.RationalNumberType LoopTargetCurrent
            => Battery is { RequestedPowerW: > 0 } b
                   ? Rat((short) Math.Min((double) MaxCurrentAmps,
                                          Math.Max(1, Math.Round(b.RequestedPowerW * b.PowerFactor / LoopNominalVolts))))
                   : Rat(120);

        /// <summary>
        /// The setpoint of a <b>Scheduled bidirectional</b> loop: negative while the car gives energy back
        /// (<see cref="Evcc20Base.ScheduledDischargePowerW"/>), the charging setpoint otherwise.
        /// </summary>
        /// <remarks>
        /// The granted discharge at the loop's 400 V, rounded towards zero, so the power it stands for is
        /// never above what the <c>DischargingSchedule</c> and the profile allow (`[V2G20-1547]`). Held inside
        /// the declared current envelope, and zero once the pack is empty.
        /// </remarks>
        protected Dc20.RationalNumberType ScheduledBptTargetCurrent
            => ScheduledDischargeW is { } watts
                   ? Rat((short) -Math.Min(MaxCurrentAmps, Math.Floor(watts / LoopNominalVolts)))
                   : LoopTargetCurrent;

        /// <summary>The declared current envelope as a plain number, for deriving a request from a power.</summary>
        protected virtual short MaxCurrentAmps => 200;

        /// <summary>
        /// The state of charge the car tells the station it is heading for, at DC_ChargeParameterDiscovery.
        /// Follows <c>--target-soc</c> when a battery names one; 80 % otherwise, which is what this stood
        /// at unconditionally and is the conventional DC knee.
        /// </summary>
        /// <remarks>The schema's percentage is a signed byte, which 0..100 fits into.</remarks>
        protected sbyte DeclaredTargetSoC
            => Battery?.TargetSoC is { } t ? (sbyte) Math.Clamp(Math.Round(t), 0, 100) : (sbyte) 80;

        /// <summary>Watts as a -20 DC rational, scaled down only as far as the 16-bit value needs: 9 kW
        /// goes out as 9 000×10⁰, 50 kW as 5 000×10¹, an MCS 3.75 MW as 3 750×10³. See
        /// <see cref="Evcc20Base.ScaledRational"/> — including why this used to claim otherwise.</summary>
        /// <remarks>Protected rather than private so a test can reach it: the saturation in
        /// <see cref="Evcc20Base.WattsRational"/> is the kind of edge a session-level test never exercises,
        /// and it was a silent overflow until review.</remarks>
        protected static Dc20.RationalNumberType Watts(double watts)
        {
            var (value, exponent) = ScaledRational(watts);
            return Rat(value, exponent);
        }

        /// <summary>Watt-hours as a -20 DC rational. Same arithmetic as <see cref="Watts"/> — the rational
        /// carries no unit, the field does — and named apart so a call site says which it is sending.</summary>
        protected static Dc20.RationalNumberType WattHours(double wattHours)
        {
            var (value, exponent) = ScaledRational(wattHours);
            return Rat(value, exponent);
        }

        /// <summary>
        /// What the car asks for as energy: how much it wants, how much it can still take, how much it
        /// needs. All three shrink as the pack fills, because they are what is left; the 30 / 60 / 10 kWh
        /// below is what every recorded run carries and what a car without a pack still sends.
        /// </summary>
        protected Dc20.RationalNumberType LoopTargetEnergy
            => EnergyRequestWh is { } e ? WattHours(e.Target)  : Rat(30, 3);
        protected Dc20.RationalNumberType LoopMaximumEnergy
            => EnergyRequestWh is { } e ? WattHours(e.Maximum) : Rat(60, 3);
        protected Dc20.RationalNumberType LoopMinimumEnergy
            => EnergyRequestWh is { } e ? WattHours(e.Minimum) : Rat(10, 3);

        /// <summary>The same three where Scheduled leaves them optional: absent unless a pack has
        /// something to say, which is where they stood before there were packs.</summary>
        protected Dc20.RationalNumberType? ScheduledTargetEnergy  => Battery is null ? null : LoopTargetEnergy;
        protected Dc20.RationalNumberType? ScheduledMaximumEnergy => Battery is null ? null : LoopMaximumEnergy;
        protected Dc20.RationalNumberType? ScheduledMinimumEnergy => Battery is null ? null : LoopMinimumEnergy;

        protected override async Task RunChargeParameterDiscoveryAsync(CancellationToken ct)
        {
            // Asking in kind on the direction axis (see Evcc20Base.BidirectionalService): under a BPT service
            // the EV declares what it can take *and* what it can give back, in the BPT_ subtype. The discharge
            // envelope mirrors the charge one — this vehicle is symmetric, which is the common case and keeps
            // the two halves from drifting apart as separate literals. Both arms read the virtual envelope
            // above, so an MCS truck that discharges declares megawatts in *both* directions rather than
            // raising only the half it charges through. It mirrors in magnitude: on the wire the discharge
            // half is negative (see Discharging below).
            Dc20.DC_CPDReqEnergyTransferModeType transferMode = BidirectionalService
                ? new Dc20.BPT_DC_CPDReqEnergyTransferModeType(
                      EVMaximumChargePower: MaxPower, EVMinimumChargePower: Rat(0),
                      EVMaximumChargeCurrent: MaxCurrent, EVMinimumChargeCurrent: Rat(0),
                      EVMaximumVoltage: MaxVoltage, EVMinimumVoltage: MinVoltage, TargetSOC: DeclaredTargetSoC,
                      EVMaximumDischargePower: Discharging(MaxPower), EVMinimumDischargePower: Discharging(Rat(0)),
                      EVMaximumDischargeCurrent: Discharging(MaxCurrent), EVMinimumDischargeCurrent: Discharging(Rat(0)))
                : new Dc20.DC_CPDReqEnergyTransferModeType(
                      EVMaximumChargePower: MaxPower, EVMinimumChargePower: Rat(0),
                      EVMaximumChargeCurrent: MaxCurrent, EVMinimumChargeCurrent: Rat(0),
                      EVMaximumVoltage: MaxVoltage, EVMinimumVoltage: MinVoltage, TargetSOC: DeclaredTargetSoC);

            var req = new Dc20.DC_ChargeParameterDiscoveryReq(SessionCtx.ToDcHeader(), transferMode);

            var (set, message) = await ExchangeRaw(MessageSet.Iso20DC,
                dest => Dc20.DcCodec.TryEncode(req, dest, out int n) ? n : throw EncodeFailed(), ct);
            Expect<Dc20.DC_ChargeParameterDiscoveryRes>(set, message, MessageSet.Iso20DC);
        }

        protected override async Task RunPreChargeSequenceAsync(CancellationToken ct)
        {
            var cableGuard = Ongoing("DC_CableCheck");
            while (true)
            {
                var (set, message) = await ExchangeRaw(MessageSet.Iso20DC,
                    dest => Dc20.DcCodec.TryEncode(new Dc20.DC_CableCheckReq(SessionCtx.ToDcHeader()), dest, out int n) ? n : throw EncodeFailed(), ct);
                var res = Expect<Dc20.DC_CableCheckRes>(set, message, MessageSet.Iso20DC);
                if (res.EVSEProcessing == Dc20.Processing.Finished) break;
                cableGuard.Tick();
                await PollDelay.Wait(PollInterval, ct);
            }

            var preChargeReq = new Dc20.DC_PreChargeReq(SessionCtx.ToDcHeader(), Dc20.Processing.Finished,
                EVPresentVoltage: Rat(0), EVTargetVoltage: Rat(400));
            var (preSet, preMessage) = await ExchangeRaw(MessageSet.Iso20DC,
                dest => Dc20.DcCodec.TryEncode(preChargeReq, dest, out int n) ? n : throw EncodeFailed(), ct);
            Expect<Dc20.DC_PreChargeRes>(preSet, preMessage, MessageSet.Iso20DC);
        }

        protected override async Task RunChargeLoopIterationAsync(CancellationToken ct)
        {
            // Asking in kind, the mirror of [V2G20-1600], on both axes at once: the request's control mode
            // must be the one the session negotiated (Dynamic states what the battery needs and what the car
            // can take, and lets the station choose the setpoint; Scheduled names the setpoint itself), and
            // its direction must be the one the selected service carries.
            Dc20.CLReqControlModeType controlMode = (PreferDynamicControlMode, BidirectionalService) switch
            {
                // The Dynamic discharge triple is *mandatory* in the BPT subtype, and rightly: a station
                // asked to steer a bidirectional session cannot do it without knowing how far either way.
                (true, true) => new Dc20.BPT_Dynamic_DC_CLReqControlModeType(
                      DepartureTime:             DepartureTime,
                      EVTargetEnergyRequest:     LoopTargetEnergy,
                      EVMaximumEnergyRequest:    LoopMaximumEnergy,
                      EVMinimumEnergyRequest:    LoopMinimumEnergy,
                      EVMaximumChargePower:      LoopMaxPower,
                      EVMinimumChargePower:      Rat(1,  3),    //  1 kW
                      EVMaximumChargeCurrent:    LoopMaxCurrent,
                      EVMaximumVoltage:          MaxVoltage,
                      EVMinimumVoltage:          Rat(200),
                      // The charge request mirrored while the pack has something to give, zero once
                      // it is empty (see Evcc20Base.OffersDischarge).
                      EVMaximumDischargePower:   Discharging(OffersDischarge ? LoopMaxPower   : Rat(0)),
                      EVMinimumDischargePower:   Discharging(OffersDischarge ? Rat(1, 3)      : Rat(0)),   //  1 kW
                      EVMaximumDischargeCurrent: Discharging(OffersDischarge ? LoopMaxCurrent : Rat(0)),
                      EVMaximumV2XEnergyRequest: null, EVMinimumV2XEnergyRequest: null),

                (true, false) => new Dc20.Dynamic_DC_CLReqControlModeType(
                      DepartureTime:          DepartureTime,
                      EVTargetEnergyRequest:  LoopTargetEnergy,
                      EVMaximumEnergyRequest: LoopMaximumEnergy,
                      EVMinimumEnergyRequest: LoopMinimumEnergy,
                      EVMaximumChargePower:   LoopMaxPower,
                      EVMinimumChargePower:   Rat(1,  3),    //  1 kW
                      EVMaximumChargeCurrent: LoopMaxCurrent,
                      EVMaximumVoltage:       MaxVoltage,
                      EVMinimumVoltage:       Rat(200)),

                // Scheduled's limits are all optional, charge and discharge alike, so the two arms below
                // differ only in the discharge envelope — which is the whole of what makes this request
                // bidirectional. Stating it rather than leaving it null: a BPT request that names no
                // discharge limit tells the station nothing the plain type would not have.
                (false, true) => new Dc20.BPT_Scheduled_DC_CLReqControlModeType(
                      EVTargetEnergyRequest:  ScheduledTargetEnergy,
                      EVMaximumEnergyRequest: ScheduledMaximumEnergy,
                      EVMinimumEnergyRequest: ScheduledMinimumEnergy,
                      EVTargetCurrent: ScheduledBptTargetCurrent, EVTargetVoltage: Rat(LoopNominalVolts),
                      null, null, null, null, null,
                      EVMaximumDischargePower:   Discharging(OffersDischarge ? MaxPower   : Rat(0)),
                      EVMinimumDischargePower:   Discharging(Rat(0)),
                      EVMaximumDischargeCurrent: Discharging(OffersDischarge ? MaxCurrent : Rat(0))),

                _ => new Dc20.Scheduled_DC_CLReqControlModeType(
                      EVTargetEnergyRequest:  ScheduledTargetEnergy,
                      EVMaximumEnergyRequest: ScheduledMaximumEnergy,
                      EVMinimumEnergyRequest: ScheduledMinimumEnergy,
                      EVTargetCurrent: LoopTargetCurrent, EVTargetVoltage: Rat(LoopNominalVolts),
                      null, null, null, null, null),
            };

            var req = new Dc20.DC_ChargeLoopReq(SessionCtx.ToDcHeader(), DisplayParameters: null,
                MeterInfoRequested: RequestMeterInfo,
                EVPresentVoltage: Rat(LoopNominalVolts), CLReqControlMode: controlMode);

            // Table 217 gives DC_ChargeLoopReq 0,5 s where the ordinary message gets 2 s — the contactor
            // is closed, and this is the one message pair the standard tightens on the EVCC's side too.
            var (set, message) = await ExchangeRaw(MessageSet.Iso20DC,
                dest => Dc20.DcCodec.TryEncode(req, dest, out int n) ? n : throw EncodeFailed(), ct,
                ChargeLoopMsgTimeout);
            var response = Expect<Dc20.DC_ChargeLoopRes>(set, message, MessageSet.Iso20DC);

            NoteMeterInfo(response.MeterInfo is not null);

            // [V2G20-1477]: the station asks for a service renegotiation through the otherwise
            // absent EVSEStatus. The base class acts on it once this iteration is finished and the
            // contactor is open — it cannot see this type, which is why the loop reports it.
            NoteRenegotiationRequest(response.EVSEStatus?.EVSENotification == Dc20.EvseNotification.ServiceRenegotiation);
            NoteTerminateRequest    (response.EVSEStatus?.EVSENotification == Dc20.EvseNotification.Terminate);

            // The EV's own voltage — it sent EVPresentVoltage above, and a DC vehicle really does
            // measure that at its own inlet — times the current the station reports. Half-borrowed on
            // purpose: -20 DC gives the vehicle no field for a current it measured itself, and
            // inventing one from EVTargetCurrent would be a *request* rather than a measurement, and
            // would not exist at all in Dynamic mode.
            Meter.Sample((double) Dc20Rational.ToDecimal(req.EVPresentVoltage),
                         (double) Dc20Rational.ToDecimal(response.EVSEPresentCurrent));

            // After the sample, so the station's reading is paired with the vehicle's count of the
            // same iteration.
            if (response.MeterInfo is { } meterInfo)
                NoteStationReading(meterInfo.MeterID, meterInfo.ChargedEnergyReadingWh,
                                   meterInfo.MeterSignature is not null, meterInfo.MeterTimestamp,
                                   meterInfo.BPT_DischargedEnergyReadingWh);

            // [V2G20-1083]: the station asks the vehicle to sign what this response carried.
            if (response.EVSEStatus?.EVSENotification == Dc20.EvseNotification.MeteringConfirmation)
                await ConfirmMeteringAsync(response.MeterInfo is { } reading ? MeteringConfirmation.ToCommon(reading) : null,
                                           response.Receipt   is { } receipt ? MeteringConfirmation.ToCommon(receipt) : null,
                                           ct);
        }

        protected override async Task RunPostChargeSequenceAsync(CancellationToken ct)
        {
            var req = new Dc20.DC_WeldingDetectionReq(SessionCtx.ToDcHeader(), Dc20.Processing.Finished);
            var (set, message) = await ExchangeRaw(MessageSet.Iso20DC,
                dest => Dc20.DcCodec.TryEncode(req, dest, out int n) ? n : throw EncodeFailed(), ct);
            Expect<Dc20.DC_WeldingDetectionRes>(set, message, MessageSet.Iso20DC);
        }

        private static T Expect<T>(MessageSet actualSet, object message, MessageSet expectedSet)
        {
            if (actualSet != expectedSet || message is not T typed)
                throw new SessionAborted($"expected a {typeof(T).Name} on {expectedSet}, got {message.GetType().Name} on {actualSet}.");
            return typed;
        }

        private static Dc20.RationalNumberType Rat(short value, sbyte exponent = 0) => new(exponent, value);

        /// <summary>A limit on energy flowing from the vehicle, as it goes on the wire: negative.</summary>
        /// <remarks>`[V2G20-1213]` sets parameters used for discharging negative, for AC and DC BPT alike,
        /// under the `[V2G20-1035]` rule that negative is the direction from the vehicle; every comparison
        /// between limits in the standard is written on absolute values. EVerest 2026.10.0's EV and station
        /// send theirs that way. A magnitude already given negative stays negative.</remarks>
        protected static Dc20.RationalNumberType Discharging(Dc20.RationalNumberType magnitude)
            => magnitude with { Value = (short) -Math.Abs(magnitude.Value) };

        private static InvalidOperationException EncodeFailed() => new("EXI encode failed (buffer too small?).");
    }
}
