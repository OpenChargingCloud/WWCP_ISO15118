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

namespace cloud.charging.open.protocols.ISO15118.Session
{
    /// <summary>
    /// ISO 15118-20's SECC time as it stands on the wire: microseconds, in the <c>TimeStamp</c> of every
    /// message header ([V2G20-1534]) and in <c>MeterInfo.MeterTimestamp</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Until 2026-12-30 both our roles sent and read whole seconds. Against EVerest 2026.10.x, which sends
    /// microseconds, the car then multiplied microseconds by 10^6 for the <c>TimeAnchor</c> of its
    /// <c>EVPowerProfile</c>, and the product overflowed 64 bits.
    /// </para>
    /// <para>
    /// <b>-2 is different.</b> Its <c>EVSETimeStamp</c> and <c>TMeter</c> are seconds, and nothing here is
    /// for them.
    /// </para>
    /// </remarks>
    public static class SeccTime
    {

        /// <summary>Microseconds in a second.</summary>
        public const ulong MicrosecondsPerSecond = 1_000_000;

        // How far a peer's clock may be off for its stamp still to be taken as seconds.
        private const ulong SecondsWindow = 86_400;

        // April 2022, when -20 was published. A clock before that is not set.
        private const ulong FirstPossible = 1_648_771_200 * MicrosecondsPerSecond;

        // Year 9999. Beyond it a stamp is no time, and the sums below could leave 64 bits.
        private const ulong LastPossible = 253_402_300_799 * MicrosecondsPerSecond;

        /// <summary>Whether a car whose own clock says this knows the time at all ([V2G20-1535]).</summary>
        public static bool IsKnown(ulong ownMicroseconds) => ownMicroseconds >= FirstPossible;

        /// <summary>Whether a peer's stamp can be a time.</summary>
        public static bool IsTime(ulong microseconds) => microseconds <= LastPossible;

        /// <summary>A moment as -20 writes it.</summary>
        public static ulong Microseconds(DateTimeOffset at)
            => (ulong) ((at - DateTimeOffset.UnixEpoch).Ticks / TimeSpan.TicksPerMicrosecond);

        /// <summary>
        /// A peer's stamp in microseconds, and how finely the peer stated it.
        /// </summary>
        /// <param name="stamp">The value from the wire.</param>
        /// <param name="ownMicroseconds">This side's clock at that moment, in microseconds.</param>
        /// <remarks>
        /// Stamps are microseconds. But Josev, eVDriveFlow and EVerest up to 2026.02 send seconds, and
        /// read as microseconds that is half an hour after the epoch. So a value that is within a day of
        /// our own clock when read as seconds is taken as seconds. A station that counts from its own
        /// start ([V2G20-1532]) could be mistaken for one only during a fraction of a second.
        /// </remarks>
        public static (ulong Microseconds, TimeSpan Resolution) Read(ulong stamp, ulong ownMicroseconds)
        {

            var own  = ownMicroseconds / MicrosecondsPerSecond;
            var away = stamp > own ? stamp - own : own - stamp;

            // The first day after the epoch is no clock that could vouch for anything.
            return own > SecondsWindow && away <= SecondsWindow
                       ? (stamp * MicrosecondsPerSecond, TimeSpan.FromSeconds(1))
                       : (stamp, TimeSpan.FromMicroseconds(1));

        }

    }
}
