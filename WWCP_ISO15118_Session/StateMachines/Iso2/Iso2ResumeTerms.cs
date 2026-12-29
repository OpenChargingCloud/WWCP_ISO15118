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

using cloud.charging.open.protocols.ISO15118_2.Generated;

namespace cloud.charging.open.protocols.ISO15118.StateMachines.Iso2
{

    /// <summary>
    /// What a <c>-2</c> station has to provide again when a paused session is resumed ([V2G2-741]), besides
    /// the session id and the charge service.
    /// </summary>
    /// <param name="PaymentOption">The payment option the car had selected. The resumed session offers this
    /// one alone.</param>
    /// <param name="Schedules">The schedule offer the car had chosen a tuple from, as it was sent.</param>
    /// <param name="SelectedTupleId">The tuple the car had chosen. It has to be on offer again, under the
    /// same id.</param>
    /// <param name="OfferedAt">When that offer was sent, by the station's clock. The times in a schedule are
    /// relative to its message, so this is what the elapsed time is counted from.</param>
    public sealed record Iso2ResumeTerms(PaymentOption       PaymentOption,
                                         SAScheduleListType  Schedules,
                                         byte                SelectedTupleId,
                                         DateTimeOffset      OfferedAt)
    {

        /// <summary>
        /// The schedule offer with everything before <paramref name="now"/> taken off: the period is shorter
        /// by the time that has passed, and each limit and price still applies at the moment it did before.
        /// </summary>
        /// <returns>Null when nothing is left of the tuple the car had chosen. Then there is nothing to
        /// provide again, and the station has to make a new offer.</returns>
        public SAScheduleListType? RemainingAt(DateTimeOffset now)
        {

            // Whole seconds, rounded down: the schema has no finer unit. A clock that was set back must not
            // make the schedule longer.
            var elapsed = (long) Math.Max(0, (now - OfferedAt).TotalSeconds);

            var tuples  = Schedules.SAScheduleTuple
                                   .Select(tuple => Remaining(tuple, elapsed))
                                   .OfType<SAScheduleTupleType>()
                                   .ToArray();

            return tuples.Any(tuple => tuple.SAScheduleTupleID == SelectedTupleId)
                       ? new SAScheduleListType(tuples)
                       : null;

        }

        private static SAScheduleTupleType? Remaining(SAScheduleTupleType tuple, long elapsed)
        {

            var limits = Remaining(tuple.PMaxSchedule.PMaxScheduleEntry, entry => entry.TimeInterval,
                                   (entry, interval) => entry with { TimeInterval = interval }, elapsed);

            if (limits.Length == 0)
                return null;

            var prices = tuple.SalesTariff is null
                             ? []
                             : Remaining(tuple.SalesTariff.SalesTariffEntry, entry => entry.TimeInterval,
                                         (entry, interval) => entry with { TimeInterval = interval }, elapsed);

            return tuple with
                   {
                       PMaxSchedule = new PMaxScheduleType(limits),
                       SalesTariff  = prices.Length == 0
                                          ? null
                                          : tuple.SalesTariff! with { SalesTariffEntry = prices },
                   };

        }

        /// <summary>The entries that still apply, on a clock that starts <paramref name="elapsed"/> seconds
        /// later. An entry ends with its duration or when the next one starts, whichever comes first; a last
        /// entry without a duration has no end.</summary>
        private static T[] Remaining<T>(IReadOnlyList<T> entries, Func<T, IntervalType> intervalOf,
                                        Func<T, IntervalType, T> withInterval, long elapsed)
        {

            var remaining = new List<T>();

            for (var i = 0; i < entries.Count; i++)
            {

                // The only kind the schema has a use for here. Another one is not relative to the message,
                // so time passing does not change it.
                if (intervalOf(entries[i]) is not RelativeTimeIntervalType interval)
                {
                    remaining.Add(entries[i]);
                    continue;
                }

                var next = i + 1 < entries.Count && intervalOf(entries[i + 1]) is RelativeTimeIntervalType following
                               ? following.Start
                               : long.MaxValue;

                var end  = interval.Duration is { } duration
                               ? Math.Min(next, (long) interval.Start + duration)
                               : next;

                if (end <= elapsed)
                    continue;

                var start = Math.Max(interval.Start, elapsed);

                remaining.Add(withInterval(entries[i],
                                           new RelativeTimeIntervalType(
                                               Start:    (uint) (start - elapsed),
                                               Duration: interval.Duration is { } length
                                                             ? (uint) (interval.Start + (long) length - start)
                                                             : null)));

            }

            return [.. remaining];

        }

    }

}
