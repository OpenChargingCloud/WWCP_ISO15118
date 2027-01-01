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

using CommonHeader = cloud.charging.open.protocols.ISO15118_20.CommonMessages.Generated.MessageHeaderType;
using DcHeader = cloud.charging.open.protocols.ISO15118_20.DC.Generated.MessageHeaderType;
using AcHeader = cloud.charging.open.protocols.ISO15118_20.AC.Generated.MessageHeaderType;

namespace cloud.charging.open.protocols.ISO15118.Session
{
    /// <summary>
    /// ISO 15118-20's per-schema-set assemblies are self-contained (no cross-references between
    /// CommonMessages/DC/AC), so <c>MessageHeaderType</c> is a structurally identical but distinct CLR
    /// type per message set. This holds the session's actual state (the SECC-assigned SessionID, a
    /// monotonic TimeStamp) and renders it into whichever namespace's header the next outgoing message
    /// needs — the concrete fix for that duplication when a -20 session crosses from a CommonMessages
    /// phase to a DC/AC phase and back.
    /// </summary>
    public sealed class SessionContext(TimeProvider clock)
    {
        public byte[] SessionId { get; set; } = new byte[8];

        /// <summary>
        /// When set, outgoing headers carry <b>this</b> SessionID instead of <see cref="SessionId"/>.
        /// Null (the default) is what every conformant peer does and what every recorded session holds.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Only the <b>car</b> ever sets it — <c>Evcc20Base.SendSessionId</c>, applied after SessionSetup
        /// so the opening request still carries the "new session" or resume id that `[V2G20-460]` excludes
        /// from the rule. No station of ours touches it, which is why it lives here rather than being
        /// duplicated across the three header shapes at every call site.
        /// </para>
        /// <para>
        /// It exists so a station's duty to refuse a foreign SessionID is reachable from a session at all.
        /// The `-2` twin (<c>Evcc2.SendSessionId</c>) was added on 2026-08-11 and immediately found a
        /// station that serves the all-zero id; this is the same instrument for `-20`.
        /// </para>
        /// </remarks>
        public byte[]? SendSessionIdOverride { get; set; }

        private byte[] OutgoingId => SendSessionIdOverride ?? SessionId;

        /// <summary>
        /// How far SECC time is ahead of this side's own clock. Null while it is not known, and always at a
        /// station, whose own clock <em>is</em> SECC time.
        /// </summary>
        /// <remarks>
        /// The car's own clock is not set by this: it only adds the difference (note 2 to [V2G20-1534]).
        /// Settable because a car that resumes a session knows it already
        /// (<see cref="ResumableSession.SeccOffset"/>).
        /// </remarks>
        public TimeSpan? SeccOffset { get; set; }

        private ulong _lastTimeStamp;

        /// <summary>
        /// The stamp for the next message: SECC time now, in microseconds ([V2G20-1534]), and always later than
        /// the one before ([V2G20-1537]), also when the clock stands still or is set back. So one header is one
        /// message; build none just to look at it.
        /// </summary>
        private ulong NextTimeStamp()
        {

            var now = (long) SeccTime.Microseconds(clock.GetUtcNow())
                    + (SeccOffset ?? TimeSpan.Zero).Ticks / TimeSpan.TicksPerMicrosecond;

            return _lastTimeStamp = Math.Max((ulong) Math.Max(0, now), _lastTimeStamp + 1);

        }

        /// <summary>
        /// Car only: takes the station's <c>SessionSetupRes</c> as the reference for every later stamp
        /// ([V2G20-1536]).
        /// </summary>
        /// <param name="seccMicroseconds">Its <c>TimeStamp</c>, in microseconds.</param>
        /// <param name="received">When it came in, on this side's clock.</param>
        /// <param name="joined">Whether the station joined the paused session this car asked for.</param>
        /// <remarks>
        /// The opening stamp was a guess and may lie ahead of the station. In a new session the stamps may then
        /// go back this once ([V2G20-1538]). A resumed session that already spoke SECC time never goes back. A
        /// value that is no time changes nothing.
        /// <para>The car runs behind by as long as the response was under way. EVerest 2026.10.1 stamps when it builds a
        /// response and sends up to 100 ms later, so there a request can carry an earlier stamp than the response
        /// before it.</para>
        /// </remarks>
        public void Synchronize(ulong seccMicroseconds, DateTimeOffset received, bool joined)
        {

            if (!SeccTime.IsTime(seccMicroseconds))
                return;

            if (!joined || SeccOffset is null)
                _lastTimeStamp = seccMicroseconds;

            SeccOffset = TimeSpan.FromTicks(((long) seccMicroseconds - (long) SeccTime.Microseconds(received))
                                            * TimeSpan.TicksPerMicrosecond);

        }

        /// <summary>
        /// The header of a car's <c>SessionSetupReq</c>: its best guess of SECC time, or zero when its clock was
        /// never set ([V2G20-1535]).
        /// </summary>
        public CommonHeader ToOpeningHeader()
            => SeccOffset is not null || SeccTime.IsKnown(SeccTime.Microseconds(clock.GetUtcNow()))
                   ? ToCommonHeader()
                   : new(OutgoingId, 0, Signature: null);

        public CommonHeader ToCommonHeader() => new(OutgoingId, NextTimeStamp(), Signature: null);
        public DcHeader ToDcHeader() => new(OutgoingId, NextTimeStamp(), Signature: null);
        public AcHeader ToAcHeader() => new(OutgoingId, NextTimeStamp(), Signature: null);
    }
}
