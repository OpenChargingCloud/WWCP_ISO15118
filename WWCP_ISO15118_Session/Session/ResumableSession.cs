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

using cloud.charging.open.protocols.ISO15118.StateMachines.Iso2;

namespace cloud.charging.open.protocols.ISO15118.Session
{

    /// <summary>
    /// What one connection hands the next when a session pauses rather than terminates.
    /// </summary>
    /// <param name="SessionId">
    /// The paused session's id, which the resuming SessionSetupReq carries in its header.
    /// </param>
    /// <param name="Binding">
    /// Proof of <em>who</em> paused it — ISO 15118-20 only, and null for `-2`, which has no such concept:
    /// there the session id alone is the whole rule. See <c>StateMachines.Iso20.SessionBinding20</c>.
    /// </param>
    /// <param name="EnergyServiceId">
    /// The energy-transfer service the session had settled on. A resumed `-20` session does not repeat
    /// service negotiation, so this is the only way the next connection learns it; `-2` renegotiates it
    /// anyway and leaves this at 0.
    /// </param>
    /// <param name="DeliveredWh">
    /// What the paused session had already charged, so the resumed one can ask for the remainder:
    /// `[V2G2-743]` requires a `-2` EVCC to send <c>EAmount</c> reduced by the energy already charged.
    /// Only needed where nothing else remembers — a car whose pack is carried across the pause has the
    /// better answer in the pack, and <c>Evcc2</c> prefers it. See <c>Iso2.Evcc2.AlreadyChargedWh</c>.
    /// </param>
    /// <param name="Iso2Terms">
    /// What a `-2` station had offered and the car had selected, so the resumed session can be given the same
    /// again (`[V2G2-741]`). Null for `-20`, for a car, and where only the id is known.
    /// </param>
    /// <param name="SeccOffset">
    /// How far the station's clock was ahead of the car's, `-20` only: the car opens the resumed session in SECC
    /// time with it, because there its stamps may not go back again (`[V2G20-1538]` exempts new sessions).
    /// </param>
    /// <remarks>
    /// These travel together because they are only meaningful together, and because keeping them apart
    /// is how the session id came to be offered without anything to authenticate it — the defect this type
    /// exists downstream of.
    /// </remarks>
    public sealed record ResumableSession(byte[] SessionId, byte[]? Binding, ushort EnergyServiceId,
                                          Double DeliveredWh = 0,
                                          Iso2ResumeTerms? Iso2Terms = null,
                                          TimeSpan? SeccOffset = null);

}
