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

using cloud.charging.open.protocols.ISO15118_20.CommonMessages.Generated;
using cloud.charging.open.protocols.ISO15118.EXI.Dispatch;

using Ac20         = cloud.charging.open.protocols.ISO15118_20.AC.Generated;
using Ac20Rational = cloud.charging.open.protocols.ISO15118_20.AC.RationalNumber;

namespace cloud.charging.open.protocols.ISO15118.StateMachines.Iso20
{
    /// <summary>
    /// -20 AC's diverging middle: AC-specific charge-parameter discovery and one AC charge-loop
    /// iteration. No CableCheck/PreCharge/WeldingDetection (DC-only). <c>AC.Generated</c> is aliased
    /// (<c>Ac20</c>) for the same reason as <see cref="Secc20Dc"/> — it redeclares
    /// <c>ResponseCode</c>/<c>Processing</c>/<c>RationalNumberType</c>/etc. as distinct CLR types.
    /// <para>
    /// Unsealed to match <see cref="Secc20Dc"/>, which never was: the difference was an accident, and a test
    /// that needs to watch what a station received (<c>Evcc20DynamicModeTests</c>) should not be able to do
    /// that for DC and not for AC.
    /// </para>
    /// </summary>
    public class Secc20Ac(TimeSpan sequenceTimeout, TimeProvider clock) : Secc20Base(sequenceTimeout, clock)
    {
        protected override bool HasPreChargeSequence => false;
        protected override bool HasPostChargeSequence => false;
        protected override IReadOnlyList<ushort> EnergyServiceIds => new ushort[] { 1, 5 };   // AC + AC_BPT

        /// <summary>What this outlet can supply, 22 kW — the same figure the discovery response and the
        /// Dynamic target below announce, and the ceiling on what it will meter.</summary>
        private const double MaxPowerW = 22_000;

        /// <summary>
        /// Ask the vehicle to discharge at this power, in watts, in every charge loop of a bidirectional
        /// session in <b>Dynamic</b> control mode, and offer a <c>DischargingSchedule</c> down to it in
        /// <b>Scheduled</b> mode, where the vehicle chooses. Null (the default) offers charging, as this
        /// station always did.
        /// </summary>
        /// <remarks>
        /// <para>
        /// AC has no setpoint the station serves, unlike DC's current: the vehicle's charger moves the
        /// energy, so the station asks and the vehicle follows. In Dynamic mode the ask is
        /// <c>EVSETargetActivePower</c>, negative for energy from the vehicle to the station
        /// (`[V2G20-1035]`, `[V2G20-1213]`), and the vehicle shall adjust to it as fast as it can
        /// (`[V2G20-1825]`). The station then meters what the vehicle reports in
        /// <c>EVPresentActivePower</c>, as it does when charging, so a vehicle that ignored the ask would
        /// be seen to.
        /// </para>
        /// <para>
        /// Held inside this outlet's 22 kW and the vehicle's own <c>EVMaximumDischargePower</c>. Encoded in
        /// tens of watts, so 11 kW goes out as −1 100 × 10¹.
        /// </para>
        /// </remarks>
        public double? DischargePowerW { get; init; }

        /// <summary>The <c>DischargingSchedule</c>'s bound: <see cref="DischargePowerW"/>, held inside this
        /// outlet's 22 kW.</summary>
        protected override double? ScheduledDischargeLimitW
            => DischargePowerW is { } watts ? Math.Min(watts, MaxPowerW) : null;

        /// <summary>Answers AC charge-parameter discovery in kind, and refuses a direction that contradicts
        /// the selected service — see <see cref="Secc20Dc.HandleChargeParameterDiscovery"/> for the rule, the
        /// live refusal it came from, and why the mode is still built in kind on a refusal. The same rule
        /// applies here for the same reason: AC_BPT (service 5) is a bidirectional service, and this station
        /// advertises it.</summary>
        protected override (MessageSet Set, object Response) HandleChargeParameterDiscovery(object request)
        {
            var req = (Ac20.AC_ChargeParameterDiscoveryReq)request;
            bool bidirectionalRequest = req.AC_CPDReqEnergyTransferMode is Ac20.BPT_AC_CPDReqEnergyTransferModeType;

            var mode = CpdModeInKind(bidirectionalRequest);

            var responseCode = bidirectionalRequest == BidirectionalServiceSelected
                                   ? Ac20.ResponseCode.OK
                                   : Ac20.ResponseCode.FAILED_WrongChargeParameter;

            return (MessageSet.Iso20AC, new Ac20.AC_ChargeParameterDiscoveryRes(SessionCtx.ToAcHeader(), responseCode, mode));
        }

        /// <summary>This station's charge-parameter mode, built in kind with the request. Shared with
        /// <see cref="RefuseInEnergyTransferSet"/> — see <see cref="Secc20Dc.CpdModeInKind"/> for why a
        /// refusal carries one at all.</summary>
        private Ac20.AC_CPDResEnergyTransferModeType CpdModeInKind(bool bidirectionalRequest)

            // Bidirectional (BPT) EV → advertise discharge power too; else the charge-only mode.
            => bidirectionalRequest
                ? new Ac20.BPT_AC_CPDResEnergyTransferModeType(
                    EVSEMaximumChargePower: Rat(2_200, exponent: 1), EVSEMaximumChargePower_L2: null, EVSEMaximumChargePower_L3: null,
                    EVSEMinimumChargePower: Rat(0), EVSEMinimumChargePower_L2: null, EVSEMinimumChargePower_L3: null,
                    EVSENominalFrequency: Rat(50), MaximumPowerAsymmetry: null, EVSEPowerRampLimitation: null,
                    EVSEPresentActivePower: null, EVSEPresentActivePower_L2: null, EVSEPresentActivePower_L3: null,
                    EVSEMaximumDischargePower: Discharging(Rat(2_200, exponent: 1)), EVSEMaximumDischargePower_L2: null, EVSEMaximumDischargePower_L3: null,
                    EVSEMinimumDischargePower: Discharging(Rat(0)), EVSEMinimumDischargePower_L2: null, EVSEMinimumDischargePower_L3: null)
                : new Ac20.AC_CPDResEnergyTransferModeType(
                    EVSEMaximumChargePower: Rat(2_200, exponent: 1), EVSEMaximumChargePower_L2: null, EVSEMaximumChargePower_L3: null,
                    EVSEMinimumChargePower: Rat(0), EVSEMinimumChargePower_L2: null, EVSEMinimumChargePower_L3: null,
                    EVSENominalFrequency: Rat(50), MaximumPowerAsymmetry: null, EVSEPowerRampLimitation: null,
                    EVSEPresentActivePower: null, EVSEPresentActivePower_L2: null, EVSEPresentActivePower_L3: null);

        /// <summary>The charge-loop response control mode that pairs with <paramref name="reqMode"/>.
        /// Answer strictly in kind ([V2G20-1600]); Dynamic res carries a *mandatory* EVSETargetActivePower
        /// (in dynamic mode the SECC dictates the operating point). BPT_Dynamic derives from Dynamic — match
        /// the BPT subtypes first. Shared with <see cref="RefuseInEnergyTransferSet"/>, for the reason at
        /// <see cref="Secc20Dc.ClResInKind"/>.</summary>
        private Ac20.CLResControlModeType ClResInKind(Ac20.CLReqControlModeType reqMode)

            => reqMode switch
            {
                Ac20.BPT_Dynamic_AC_CLReqControlModeType bpt => new Ac20.BPT_Dynamic_AC_CLResControlModeType(
                    DepartureTime: null, MinimumSOC: null, TargetSOC: null, AckMaxDelay: null,
                    EVSETargetActivePower: DischargeTarget(bpt) ?? Rat(2_200, exponent: 1), EVSETargetActivePower_L2: null, EVSETargetActivePower_L3: null,
                    EVSETargetReactivePower: null, EVSETargetReactivePower_L2: null, EVSETargetReactivePower_L3: null,
                    EVSEPresentActivePower: null, EVSEPresentActivePower_L2: null, EVSEPresentActivePower_L3: null),
                Ac20.Dynamic_AC_CLReqControlModeType => new Ac20.Dynamic_AC_CLResControlModeType(
                    DepartureTime: null, MinimumSOC: null, TargetSOC: null, AckMaxDelay: null,
                    EVSETargetActivePower: Rat(2_200, exponent: 1), EVSETargetActivePower_L2: null, EVSETargetActivePower_L3: null,
                    EVSETargetReactivePower: null, EVSETargetReactivePower_L2: null, EVSETargetReactivePower_L3: null,
                    EVSEPresentActivePower: null, EVSEPresentActivePower_L2: null, EVSEPresentActivePower_L3: null),
                Ac20.BPT_Scheduled_AC_CLReqControlModeType => new Ac20.BPT_Scheduled_AC_CLResControlModeType(null, null, null, null, null, null, null, null, null),
                _ => new Ac20.Scheduled_AC_CLResControlModeType(null, null, null, null, null, null, null, null, null),
            };

        protected override (MessageSet Set, object Response) HandleChargeLoop(object request)
        {
            var req   = (Ac20.AC_ChargeLoopReq)request;
            var clRes = ClResInKind(req.CLReqControlMode);

            // The station meters what the car said it is drawing, up to what this outlet can supply.
            // That is AC's control model rather than a concession: the station offers an envelope
            // (EVSETargetActivePower, announced above) and the vehicle decides what to take inside it, which
            // is why AC needs no setpoint field for the EV to be steerable — and why a car charging at 9 kW
            // from a 22 kW outlet is a station delivering 9 kW, not a disagreement. A vehicle that names no
            // present power at all is taken to be at the outlet's figure, which is where this stood before
            // it read the request.
            MeterInfoRequestedByEv = req.MeterInfoRequested;

            var drawn = req.CLReqControlMode switch
            {
                Ac20.Scheduled_AC_CLReqControlModeType s => (double) Ac20Rational.ToDecimal(s.EVPresentActivePower),
                Ac20.Dynamic_AC_CLReqControlModeType   d => (double) Ac20Rational.ToDecimal(d.EVPresentActivePower),
                _                                        => MaxPowerW,
            };
            // A bidirectional session may report energy going back, and the outlet meters it into the
            // discharge register; a charge-only one cannot, so a negative figure there still meters as 0.
            Deliver(Math.Clamp(drawn, BidirectionalServiceSelected ? -MaxPowerW : 0, MaxPowerW));

            var res = new Ac20.AC_ChargeLoopRes(SessionCtx.ToAcHeader(), Ac20.ResponseCode.OK,
                // Service renegotiation is requested via the (otherwise absent) EVSEStatus ([V2G20-1477]).
                EVSEStatus: SignalRenegotiationOnce()
                    ? new Ac20.EVSEStatusType(NotificationMaxDelay: 0, Ac20.EvseNotification.ServiceRenegotiation)
                    // [V2G20-1083]: the reading below is the one the vehicle is asked to sign.
                    : AskForMeteringConfirmation()
                        ? new Ac20.EVSEStatusType(MeteringConfirmationMaxDelay, Ac20.EvseNotification.MeteringConfirmation)
                        : null,
                MeterInfo: MeterReading() is { } m
                    ? new Ac20.MeterInfoType(m.Id, m.Wh, m.DischargedWh, null, null, m.Signature, null, m.Timestamp)
                    : null, Receipt: null, EVSETargetFrequency: null,
                CLResControlMode: clRes);
            return (MessageSet.Iso20AC, res);
        }

        /// <summary>The AC half of <see cref="Secc20Base.Refuse"/> — the two requests whose response types
        /// live in <c>AC.Generated</c>. <see cref="Secc20Dc.RefuseInEnergyTransferSet"/> carries the
        /// reasoning; AC has no CableCheck/PreCharge/WeldingDetection to refuse.</summary>
        protected override (MessageSet Set, object Response) RefuseInEnergyTransferSet(MessageSet set, object request, Refusal reason)
        {

            var code = reason == Refusal.UnknownSession
                           ? Ac20.ResponseCode.FAILED_UnknownSession
                           : Ac20.ResponseCode.FAILED_SequenceError;

            var hdr = SessionCtx.ToAcHeader();

            return request switch
            {
                Ac20.AC_ChargeParameterDiscoveryReq r => (MessageSet.Iso20AC, new Ac20.AC_ChargeParameterDiscoveryRes(hdr, code,
                                                             CpdModeInKind(r.AC_CPDReqEnergyTransferMode is Ac20.BPT_AC_CPDReqEnergyTransferModeType))),

                // No meter reading and no receipt, and Deliver() is deliberately not called: a refused loop
                // iteration must not book energy onto the meter.
                Ac20.AC_ChargeLoopReq r               => (MessageSet.Iso20AC, new Ac20.AC_ChargeLoopRes(hdr, code,
                                                             EVSEStatus: null, MeterInfo: null, Receipt: null,
                                                             EVSETargetFrequency: null,
                                                             CLResControlMode: ClResInKind(r.CLReqControlMode))),

                _                                     => base.RefuseInEnergyTransferSet(set, request, reason),
            };

        }

        protected override int EncodeAny(MessageSet set, object message, byte[] dest)
        {
            bool ok; int n;
            switch (message)
            {
                case SessionSetupRes m:                    ok = m.TryEncode(dest, out n); break;
                case AuthorizationSetupRes m:               ok = m.TryEncode(dest, out n); break;
                case AuthorizationRes m:                    ok = m.TryEncode(dest, out n); break;
                case CertificateInstallationRes m:          ok = m.TryEncode(dest, out n); break;
                case ServiceDiscoveryRes m:                 ok = m.TryEncode(dest, out n); break;
                case ServiceDetailRes m:                    ok = m.TryEncode(dest, out n); break;
                case ServiceSelectionRes m:                 ok = m.TryEncode(dest, out n); break;
                case ScheduleExchangeRes m:                 ok = m.TryEncode(dest, out n); break;
                case PowerDeliveryRes m:                    ok = m.TryEncode(dest, out n); break;
                case SessionStopRes m:                      ok = m.TryEncode(dest, out n); break;
                case Ac20.AC_ChargeParameterDiscoveryRes m:  ok = Ac20.AcCodec.TryEncode(m, dest, out n); break;
                case Ac20.AC_ChargeLoopRes m:                ok = Ac20.AcCodec.TryEncode(m, dest, out n); break;
                default: throw new InvalidOperationException($"no encoder for {message.GetType().Name}");
            }
            if (!ok) throw new InvalidOperationException("EXI encode failed (buffer too small?).");
            return n;
        }

        private static Ac20.RationalNumberType Rat(short value, sbyte exponent = 0) => new(exponent, value);

        /// <summary>A limit on energy flowing to the station, as it goes on the wire: negative
        /// (`[V2G20-1213]`; see <c>Evcc20Ac.Discharging</c>).</summary>
        private static Ac20.RationalNumberType Discharging(Ac20.RationalNumberType magnitude)
            => magnitude with { Value = (short) -Math.Abs(magnitude.Value) };

        /// <summary>The negative <c>EVSETargetActivePower</c> that asks for <see cref="DischargePowerW"/>, or
        /// null when this station is not discharging. Held inside the outlet's power and the vehicle's own
        /// <c>EVMaximumDischargePower</c>, taken by its size: `[V2G20-1213]` makes it negative, and EVerest's
        /// EV sends it so, while Josev's and eVDriveFlow's cars send it positive.</summary>
        private Ac20.RationalNumberType? DischargeTarget(Ac20.BPT_Dynamic_AC_CLReqControlModeType request)
        {
            if (DischargePowerW is not { } asked)
                return null;

            var watts = Math.Min(Math.Min(asked, MaxPowerW),
                                 Math.Abs((double) Ac20Rational.ToDecimal(request.EVMaximumDischargePower)));
            return Rat((short) -Math.Round(watts / 10), exponent: 1);
        }
    }
}
