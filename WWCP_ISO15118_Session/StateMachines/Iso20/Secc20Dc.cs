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

using Dc20         = cloud.charging.open.protocols.ISO15118_20.DC.Generated;
using Dc20Rational = cloud.charging.open.protocols.ISO15118_20.DC.RationalNumber;

namespace cloud.charging.open.protocols.ISO15118.StateMachines.Iso20
{
    /// <summary>
    /// -20 DC's diverging middle: DC-specific charge-parameter discovery, the CableCheck/PreCharge
    /// sequence, one DC charge-loop iteration, and WeldingDetection. <c>DC.Generated</c> is aliased
    /// (<c>Dc20</c>) rather than imported unqualified because it redeclares <c>ResponseCode</c>/
    /// <c>Processing</c>/<c>RationalNumberType</c>/<c>MessageHeaderType</c>/<c>EVSEStatusType</c> as
    /// distinct CLR types from <c>CommonMessages.Generated</c> — both would otherwise be ambiguous.
    /// </summary>
    public class Secc20Dc(TimeSpan sequenceTimeout, TimeProvider clock) : Secc20Base(sequenceTimeout, clock)
    {
        protected override bool HasPreChargeSequence => true;
        protected override bool HasPostChargeSequence => true;
        protected override IReadOnlyList<ushort> EnergyServiceIds => new ushort[] { 2, 6 };   // DC + DC_BPT

        /// <summary>Classifies the DC poll requests so the base can self-loop CableCheck/PreCharge/WeldingDetection
        /// until the EV sends the next-phase message (the first DC_PreChargeReq, PowerDeliveryReq, SessionStopReq).</summary>
        protected override bool IsPollFor(Phase20 phase, object request) => phase switch
        {
            Phase20.CableCheck       => request is Dc20.DC_CableCheckReq,
            Phase20.PreCharge        => request is Dc20.DC_PreChargeReq,
            Phase20.WeldingDetection => request is Dc20.DC_WeldingDetectionReq,
            _                        => base.IsPollFor(phase, request),   // PowerOn (PowerDeliveryReq start) handled by the base
        };

        /// <summary>EVSE charge/discharge power limit. Virtual so the MCS profile can raise it to
        /// megawatt scale without duplicating the whole discovery handler (see <see cref="Secc20Mcs"/>).</summary>
        protected virtual Dc20.RationalNumberType MaxPower   => Rat(5_000, exponent: 1);   //  50 kW
        protected virtual Dc20.RationalNumberType MaxCurrent => Rat(200);                  // 200 A
        protected virtual Dc20.RationalNumberType MaxVoltage => Rat(500);                  // 500 V
        protected virtual Dc20.RationalNumberType MinVoltage => Rat(50);

        // NaN: no limit below the station's own. A double, so that it can be read and written across
        // threads without a lock - the thermal monitor sets it while the charge loop reads it.
        private double currentLimit_A = double.NaN;
        private int    terminate;

        /// <summary>
        /// The current this station may deliver now, below <see cref="MaxCurrent"/> - or null for its
        /// maximum. Set from outside the session, by whatever watches the cable (the thermal monitor of an
        /// MCS coupler), and read at every charge-loop iteration: the EVSE's maximum current of a Dynamic
        /// control mode says it, and what is served never exceeds it.
        /// </summary>
        public double? CurrentLimit_A
        {
            get => Volatile.Read(ref currentLimit_A) is var limit && double.IsNaN(limit) ? null : limit;
            set => Volatile.Write(ref currentLimit_A, value is { } limit ? Math.Max(0, limit) : double.NaN);
        }

        /// <summary>
        /// Whether the vehicle is being told to end the charging - by <see cref="Terminate"/>.
        /// </summary>
        public bool TerminateRequested
            => Volatile.Read(ref terminate) != 0;

        /// <summary>
        /// Tell the vehicle, in the next charge-loop response, to end the charging: an EVSEStatus with the
        /// notification Terminate and no delay ([V2G20-1477]). The vehicle answers with
        /// PowerDelivery(Stop) and SessionStop. From then on nothing more is served.
        /// </summary>
        public void Terminate()
            => Volatile.Write(ref terminate, 1);

        /// <summary>
        /// Discharge the vehicle at this current, in amperes, in every charge loop of a bidirectional
        /// session in <b>Dynamic</b> control mode, and let it discharge up to this current in
        /// <b>Scheduled</b> mode. Null (the default) charges, as this station always did.
        /// </summary>
        /// <remarks>
        /// <para>
        /// In Dynamic mode the station sets the operating point and the vehicle states only its limits, so
        /// the station asks for this much back. In Scheduled mode the vehicle names the setpoint itself, so
        /// the station offers a <c>DischargingSchedule</c> at this current times its 400 V and serves a
        /// negative <c>EVTargetCurrent</c> up to it. The served current goes out negative in
        /// <c>EVSEPresentCurrent</c>: negative values are energy from the vehicle to the station
        /// (`[V2G20-1034]`, `[V2G20-1035]`, and `[V2G20-1213]` for DC BPT). Capped by the current allowed
        /// now, as charging is.
        /// </para>
        /// <para>
        /// The energy lands in the meter's discharge register, so a metered session's readings carry
        /// <c>BPT_DischargedEnergyReadingWh</c> and the meter signs both registers. Until 2026-11-28 no
        /// session of this project had ever moved energy back.
        /// </para>
        /// </remarks>
        public double? DischargeCurrent_A { get; init; }

        /// <summary>The <c>DischargingSchedule</c>'s bound: <see cref="DischargeCurrent_A"/> at the 400 V
        /// this station announces as <c>EVSEPresentVoltage</c>.</summary>
        protected override double? ScheduledDischargeLimitW
            => DischargeCurrent_A is { } amps ? amps * 400d : null;

        /// <summary>
        /// How much of a Scheduled discharge of <paramref name="askedAmps"/> this station serves, as a
        /// magnitude: none unless the session is bidirectional and the schedule offered a discharge, and
        /// then no more than <see cref="DischargeCurrent_A"/>, the current allowed now, and the vehicle's own
        /// <c>EVMaximumDischargeCurrent</c>, taken by its size like every discharge limit here.
        /// </summary>
        private double ScheduledDischargeAmps(Dc20.CLReqControlModeType mode, double askedAmps)
        {

            if (mode is not Dc20.BPT_Scheduled_DC_CLReqControlModeType bpt ||
                !DischargingScheduleOffered || DischargeCurrent_A is not { } offered)
                return 0;

            var amps = Math.Min(askedAmps, Math.Min(offered, AllowedCurrent_A));

            return bpt.EVMaximumDischargeCurrent is { } vehicleLimit
                       ? Math.Min(amps, Math.Abs((double) Dc20Rational.ToDecimal(vehicleLimit)))
                       : amps;

        }

        /// <summary>The most current this station can deliver at all, in amperes - what a limit is below.</summary>
        public double MaximumCurrent_A
            => (double) Dc20Rational.ToDecimal(MaxCurrent);

        /// <summary>The current this station may deliver now: its maximum, or the limit below it.</summary>
        private double AllowedCurrent_A
            => Math.Min(MaximumCurrent_A, CurrentLimit_A ?? double.MaxValue);

        /// <summary>
        /// Answers DC charge-parameter discovery in kind — a BPT request gets discharge limits back, a
        /// charge-only one does not — after checking that the direction the EV just declared is the one the
        /// service it selected actually carries.
        /// </summary>
        /// <remarks>
        /// <para>
        /// <b>The check is the newer half, and it came from being on the other end of it.</b> Answering in
        /// kind alone is not enough: it makes the EV's charge-parameter message self-consistent and says
        /// nothing about whether it agrees with ServiceSelection two exchanges earlier. So a session could
        /// negotiate DC_BPT or MCS_BPT and then charge one way under it, and this station would serve it to
        /// completion. everest-core 2026.02.1 refuses exactly that session with
        /// <c>FAILED_WrongChargeParameter</c> — it refused ours
        /// (<c>ISO15118ConformanceTests/docs/interop-runs/2026-08-05-everest-mcs-bpt/</c>) — and it is right: ISO 15118-20 carries the
        /// direction in the polymorphic type, so the selected service binds every message that follows.
        /// </para>
        /// <para>
        /// The refusal still carries a charge-parameter mode because the schema makes it mandatory, and it is
        /// built <i>in kind with the request</i> — which is what their station does too (its refusal frame is
        /// the plain type, shorter than a BPT one, in answer to our plain request). On a refusal the two
        /// readings of "in kind" point different ways; matching the request is the one an implementation that
        /// has actually sent this response chose, and the EV aborts on the code without reading the mode.
        /// </para>
        /// <para>
        /// Scoped to charge-parameter discovery, which is where the coupling was witnessed being enforced.
        /// The charge loop's control mode is checked only for the Scheduled/Dynamic axis
        /// (see <see cref="HandleChargeLoop"/>), and a session whose loop control mode contradicted its
        /// charge parameters would get past this — deliberately not guessed at without a counterparty
        /// that says so.
        /// </para>
        /// </remarks>
        protected override (MessageSet Set, object Response) HandleChargeParameterDiscovery(object request)
        {
            var req = (Dc20.DC_ChargeParameterDiscoveryReq)request;
            bool bidirectionalRequest = req.DC_CPDReqEnergyTransferMode is Dc20.BPT_DC_CPDReqEnergyTransferModeType;

            var mode = CpdModeInKind(bidirectionalRequest);

            var responseCode = bidirectionalRequest == BidirectionalServiceSelected
                                   ? Dc20.ResponseCode.OK
                                   : Dc20.ResponseCode.FAILED_WrongChargeParameter;

            return (MessageSet.Iso20DC, new Dc20.DC_ChargeParameterDiscoveryRes(SessionCtx.ToDcHeader(), responseCode, mode));
        }

        /// <summary>This station's charge-parameter mode, built in kind with the request — bidirectional
        /// (BPT) in, discharge limits out.</summary>
        /// <remarks>Lifted out of <see cref="HandleChargeParameterDiscovery"/> so
        /// <see cref="RefuseInEnergyTransferSet"/> builds the same one: the schema makes the mode mandatory
        /// on a refusal too, and the paragraphs above say why "in kind with the request" is the reading a
        /// station that has actually sent this response chose.</remarks>
        private Dc20.DC_CPDResEnergyTransferModeType CpdModeInKind(bool bidirectionalRequest)

            // Bidirectional (BPT) EV → respond with discharge limits too; else the charge-only mode.
            => bidirectionalRequest
                ? new Dc20.BPT_DC_CPDResEnergyTransferModeType(
                    EVSEMaximumChargePower: MaxPower, EVSEMinimumChargePower: Rat(0),
                    EVSEMaximumChargeCurrent: MaxCurrent, EVSEMinimumChargeCurrent: Rat(0),
                    EVSEMaximumVoltage: MaxVoltage, EVSEMinimumVoltage: MinVoltage, EVSEPowerRampLimitation: null,
                    EVSEMaximumDischargePower: Discharging(MaxPower), EVSEMinimumDischargePower: Discharging(Rat(0)),
                    EVSEMaximumDischargeCurrent: Discharging(MaxCurrent), EVSEMinimumDischargeCurrent: Discharging(Rat(0)))
                : new Dc20.DC_CPDResEnergyTransferModeType(
                    EVSEMaximumChargePower: MaxPower, EVSEMinimumChargePower: Rat(0),
                    EVSEMaximumChargeCurrent: MaxCurrent, EVSEMinimumChargeCurrent: Rat(0),
                    EVSEMaximumVoltage: MaxVoltage, EVSEMinimumVoltage: MinVoltage, EVSEPowerRampLimitation: null);

        protected override (MessageSet Set, object Response) HandleCableCheck(object request)
        {
            var req = (Dc20.DC_CableCheckReq)request;
            return (MessageSet.Iso20DC, new Dc20.DC_CableCheckRes(SessionCtx.ToDcHeader(), Dc20.ResponseCode.OK, Dc20.Processing.Finished));
        }

        protected override (MessageSet Set, object Response) HandlePreCharge(object request)
        {
            var req = (Dc20.DC_PreChargeReq)request;
            return (MessageSet.Iso20DC, new Dc20.DC_PreChargeRes(SessionCtx.ToDcHeader(), Dc20.ResponseCode.OK, Rat(390)));
        }

        /// <summary>The charge-loop response control mode that pairs with <paramref name="reqMode"/>.</summary>
        /// <remarks>
        /// Answer strictly in kind: the res control mode must be the same variant (Scheduled/Dynamic, BPT or
        /// not) as the req's ([V2G20-1600]). The Dynamic res types carry *mandatory* EVSE limits (in dynamic
        /// mode the SECC dictates the operating point); Scheduled res fields are all optional. BPT_Dynamic
        /// derives from Dynamic — match the BPT subtypes first.
        /// <para>
        /// Shared with <see cref="RefuseInEnergyTransferSet"/>, which has the same problem for the same
        /// reason: <c>CLResControlMode</c> is mandatory, so even a refused charge loop has to name a
        /// variant, and naming a different one than the request would break [V2G20-1600] in the one message
        /// where the EV is least able to argue.
        /// </para>
        /// </remarks>
        private Dc20.CLResControlModeType ClResInKind(Dc20.CLReqControlModeType reqMode)

            => reqMode switch
            {
                Dc20.BPT_Dynamic_DC_CLReqControlModeType => new Dc20.BPT_Dynamic_DC_CLResControlModeType(
                    DepartureTime: null, MinimumSOC: null, TargetSOC: null, AckMaxDelay: null,
                    EVSEMaximumChargePower: MaxPower, EVSEMinimumChargePower: Rat(0),
                    EVSEMaximumChargeCurrent: Amperes(AllowedCurrent_A), EVSEMaximumVoltage: MaxVoltage,
                    EVSEMaximumDischargePower: Discharging(MaxPower), EVSEMinimumDischargePower: Discharging(Rat(0)),
                    EVSEMaximumDischargeCurrent: Discharging(Amperes(AllowedCurrent_A)), EVSEMinimumVoltage: MinVoltage),
                Dc20.Dynamic_DC_CLReqControlModeType => new Dc20.Dynamic_DC_CLResControlModeType(
                    DepartureTime: null, MinimumSOC: null, TargetSOC: null, AckMaxDelay: null,
                    EVSEMaximumChargePower: MaxPower, EVSEMinimumChargePower: Rat(0),
                    EVSEMaximumChargeCurrent: Amperes(AllowedCurrent_A), EVSEMaximumVoltage: MaxVoltage),
                Dc20.BPT_Scheduled_DC_CLReqControlModeType => new Dc20.BPT_Scheduled_DC_CLResControlModeType(null, null, null, null, null, null, null, null),
                _ => new Dc20.Scheduled_DC_CLResControlModeType(null, null, null, null),
            };

        protected override (MessageSet Set, object Response) HandleChargeLoop(object request)
        {
            var req   = (Dc20.DC_ChargeLoopReq)request;
            var clRes = ClResInKind(req.CLReqControlMode);

            // What the station actually delivers. In Scheduled mode the EV names the setpoint, and a station
            // that ignored it would make every EV-side power request untestable against us — so serve what
            // was asked for, capped by this station's own 200 A. In Dynamic mode the SECC dictates the
            // operating point ([V2G20-1600] and the mandatory EVSE limits above), so the default stands.
            MeterInfoRequestedByEv = req.MeterInfoRequested;

            // Capped by the current allowed now - the station's maximum, or the limit below it - and nothing
            // at all once the vehicle has been told to terminate.
            var wantedAmps = req.CLReqControlMode is Dc20.Scheduled_DC_CLReqControlModeType s
                                 ? (double) Dc20Rational.ToDecimal(s.EVTargetCurrent)
                                 : 120d;
            var terminate   = TerminateRequested;
            // A discharge is held inside the vehicle's own limit as well as the station's: the EV states
            // its EVMaximumDischargeCurrent in every BPT Dynamic request, and taking more is the station
            // overriding the battery. Taken by its size: [V2G20-1213] makes it negative, and EVerest's EV
            // sends it so, while Josev's and eVDriveFlow's cars send it positive.
            var bptDynamic  = req.CLReqControlMode as Dc20.BPT_Dynamic_DC_CLReqControlModeType;
            var discharging = DischargeCurrent_A is not null && bptDynamic is not null;
            // A negative setpoint in Scheduled mode is the vehicle discharging. It is served only inside
            // the DischargingSchedule this station offered, and held to the vehicle's own discharge limit
            // as the Dynamic arm is. Outside an offer it is served as zero: until 2026-11-28 it was served
            // as asked, so any Scheduled request with a negative EVTargetCurrent discharged the vehicle,
            // BPT or not, at a station that had agreed to nothing.
            var givingBack  = wantedAmps < 0;
            var servedAmps  = terminate   ? 0d
                            : discharging ? -Math.Min(Math.Min(DischargeCurrent_A!.Value, AllowedCurrent_A),
                                                      Math.Abs((double) Dc20Rational.ToDecimal(bptDynamic!.EVMaximumDischargeCurrent)))
                            : givingBack  ? -ScheduledDischargeAmps(req.CLReqControlMode, -wantedAmps)
                                          : Math.Min(wantedAmps, AllowedCurrent_A);
            var limited     = !terminate && !discharging && Math.Abs(servedAmps) < Math.Abs(wantedAmps);
            Deliver(400d * servedAmps);   // the EVSEPresentVoltage x EVSEPresentCurrent announced below

            var res = new Dc20.DC_ChargeLoopRes(SessionCtx.ToDcHeader(), Dc20.ResponseCode.OK,
                // Service renegotiation is requested via the (otherwise absent) EVSEStatus ([V2G20-1477]);
                // a Josev EVCC reacts with PowerDelivery(Stop) + SessionStopReq(ServiceRenegotiation).
                // Terminate - the station has to end the charging - goes before a renegotiation it may also want.
                EVSEStatus: terminate
                    ? new Dc20.EVSEStatusType(NotificationMaxDelay: 0, Dc20.EvseNotification.Terminate)
                    : SignalRenegotiationOnce()
                        ? new Dc20.EVSEStatusType(NotificationMaxDelay: 0, Dc20.EvseNotification.ServiceRenegotiation)
                        // [V2G20-1083]: the reading below is the one the vehicle is asked to sign.
                        : AskForMeteringConfirmation()
                            ? new Dc20.EVSEStatusType(MeteringConfirmationMaxDelay, Dc20.EvseNotification.MeteringConfirmation)
                            : null,
                MeterInfo: MeterReading() is { } m
                    ? new Dc20.MeterInfoType(m.Id, m.Wh, m.DischargedWh, null, null, m.Signature, null, m.Timestamp)
                    : null, Receipt: null,
                EVSEPresentCurrent: Amperes(servedAmps), EVSEPresentVoltage: Rat(400),
                EVSEPowerLimitAchieved: false, EVSECurrentLimitAchieved: limited, EVSEVoltageLimitAchieved: false,
                CLResControlMode: clRes);
            return (MessageSet.Iso20DC, res);
        }

        protected override (MessageSet Set, object Response) HandleWeldingDetection(object request)
        {
            var req = (Dc20.DC_WeldingDetectionReq)request;
            return (MessageSet.Iso20DC, new Dc20.DC_WeldingDetectionRes(SessionCtx.ToDcHeader(), Dc20.ResponseCode.OK, Rat(5)));
        }

        /// <summary>The DC half of <see cref="Secc20Base.Refuse"/> — the five requests whose response types
        /// live in <c>DC.Generated</c>, which the base class cannot name.</summary>
        /// <remarks>
        /// Every voltage and current here is <b>zero</b>, and that is the point: these are the fields a
        /// working session uses to tell the car what the cable is doing, and a refused one is not doing
        /// anything. The two that are built in kind instead — the charge-parameter mode and the charge-loop
        /// control mode — are the two the schema will not let this station leave out or guess at; see
        /// <see cref="CpdModeInKind"/> and <see cref="ClResInKind"/>.
        /// </remarks>
        protected override (MessageSet Set, object Response) RefuseInEnergyTransferSet(MessageSet set, object request, Refusal reason)
        {

            var code = reason == Refusal.UnknownSession
                           ? Dc20.ResponseCode.FAILED_UnknownSession
                           : Dc20.ResponseCode.FAILED_SequenceError;

            var hdr = SessionCtx.ToDcHeader();

            return request switch
            {
                Dc20.DC_ChargeParameterDiscoveryReq r => (MessageSet.Iso20DC, new Dc20.DC_ChargeParameterDiscoveryRes(hdr, code,
                                                             CpdModeInKind(r.DC_CPDReqEnergyTransferMode is Dc20.BPT_DC_CPDReqEnergyTransferModeType))),

                Dc20.DC_CableCheckReq                 => (MessageSet.Iso20DC, new Dc20.DC_CableCheckRes(hdr, code, Dc20.Processing.Finished)),

                Dc20.DC_PreChargeReq                  => (MessageSet.Iso20DC, new Dc20.DC_PreChargeRes(hdr, code, Rat(0))),

                // No meter reading and no receipt: nothing was delivered, and Deliver() is deliberately not
                // called — a refused loop iteration must not book energy onto the meter.
                Dc20.DC_ChargeLoopReq r               => (MessageSet.Iso20DC, new Dc20.DC_ChargeLoopRes(hdr, code,
                                                             EVSEStatus: null, MeterInfo: null, Receipt: null,
                                                             EVSEPresentCurrent: Rat(0), EVSEPresentVoltage: Rat(0),
                                                             EVSEPowerLimitAchieved: false, EVSECurrentLimitAchieved: false,
                                                             EVSEVoltageLimitAchieved: false,
                                                             CLResControlMode: ClResInKind(r.CLReqControlMode))),

                Dc20.DC_WeldingDetectionReq           => (MessageSet.Iso20DC, new Dc20.DC_WeldingDetectionRes(hdr, code, Rat(0))),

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
                case Dc20.DC_ChargeParameterDiscoveryRes m:  ok = Dc20.DcCodec.TryEncode(m, dest, out n); break;
                case Dc20.DC_CableCheckRes m:                ok = Dc20.DcCodec.TryEncode(m, dest, out n); break;
                case Dc20.DC_PreChargeRes m:                 ok = Dc20.DcCodec.TryEncode(m, dest, out n); break;
                case Dc20.DC_ChargeLoopRes m:                ok = Dc20.DcCodec.TryEncode(m, dest, out n); break;
                case Dc20.DC_WeldingDetectionRes m:          ok = Dc20.DcCodec.TryEncode(m, dest, out n); break;
                default: throw new InvalidOperationException($"no encoder for {message.GetType().Name}");
            }
            if (!ok) throw new InvalidOperationException("EXI encode failed (buffer too small?).");
            return n;
        }

        private static Dc20.RationalNumberType Rat(short value, sbyte exponent = 0) => new(exponent, value);

        /// <summary>A limit on energy flowing to the station, as it goes on the wire: negative
        /// (`[V2G20-1213]`; see <c>Evcc20Dc.Discharging</c>).</summary>
        private static Dc20.RationalNumberType Discharging(Dc20.RationalNumberType magnitude)
            => magnitude with { Value = (short) -Math.Abs(magnitude.Value) };

        /// <summary>A current in whole amperes, as a rational number - the megawatt currents of MCS fit a short.
        /// Negative is a discharge, energy from the vehicle to the station (`[V2G20-1035]`).</summary>
        private static Dc20.RationalNumberType Amperes(double amperes)
            => Rat((short) Math.Clamp(Math.Round(amperes), -short.MaxValue, short.MaxValue));
    }
}
