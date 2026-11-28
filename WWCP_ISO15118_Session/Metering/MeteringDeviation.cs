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

using System.Globalization;

namespace cloud.charging.open.protocols.ISO15118.Metering;

/// <summary>
/// How far the station's reading may stray from the vehicle's own count before the vehicle ends the
/// charging over it: a fraction of the station's figure, but never less than a floor in watt-hours.
/// </summary>
/// <remarks>
/// <para>
/// A stand-in for the comparator Chargy in the Vehicle describes (a loss model and an uncertainty
/// band), and it says so: a fixed fraction knows nothing of cable losses or auxiliary loads, so it has
/// to be set wide enough to leave them room. What it does do is the part that comes after the verdict,
/// which no stack did before: end the session and give the reason on the wire.
/// </para>
/// <para>
/// The floor is there because a fraction of a small number is smaller than one iteration's rounding.
/// At the first reading of a session a 5 % limit on 37 Wh would be 1.85 Wh.
/// </para>
/// </remarks>
/// <param name="Fraction">The share of the station's figure the two may differ by, 0.05 for 5 %.</param>
/// <param name="FloorWh">The smallest difference that ever counts, in watt-hours.</param>
public sealed record MeteringDeviationLimit(double Fraction, ulong FloorWh)
{

    /// <summary>The floor <see cref="Parse"/> uses when the text names only a percentage.</summary>
    public const ulong DefaultFloorWh = 10;

    /// <summary>The difference a reading of <paramref name="stationNetWh"/> may show.</summary>
    public double LimitWh(double stationNetWh) => Math.Max(FloorWh, Fraction * Math.Abs(stationNetWh));

    /// <summary>Whether the two figures are further apart than this limit allows.</summary>
    public bool ExceededBy(double stationNetWh, double vehicleWh)
        => Math.Abs(stationNetWh - vehicleWh) > LimitWh(stationNetWh);

    /// <summary>
    /// Read a limit from the command line: <c>5</c> is 5 % with the default floor, <c>5:200</c> is 5 %
    /// but never less than 200 Wh. A point, never a comma, whatever the culture of the machine.
    /// </summary>
    public static MeteringDeviationLimit Parse(string text)
    {
        var parts   = text.Trim().TrimEnd('%').Split(':');
        var percent = double.Parse(parts[0].Trim().TrimEnd('%'), NumberStyles.Float, CultureInfo.InvariantCulture);
        if (!(percent > 0) || double.IsInfinity(percent))
            throw new FormatException($"'{text}': the deviation limit is a positive percentage");

        // A floor too large for 64 bits is as unreadable as one with letters in it, and says so the
        // same way, so a caller has one exception to catch.
        ulong floor;
        try
        {
            floor = parts.Length > 1
                        ? ulong.Parse(parts[1].Trim(), NumberStyles.None, CultureInfo.InvariantCulture)
                        : DefaultFloorWh;
        }
        catch (OverflowException)
        {
            throw new FormatException($"'{text}': the floor does not fit in 64 bits of watt-hours");
        }

        return new MeteringDeviationLimit(percent / 100d, floor);
    }

}

/// <summary>
/// Why a vehicle ended the charging over the station's meter: the reading that crossed its limit, and
/// what it said on the wire.
/// </summary>
/// <remarks>
/// <para>
/// ISO 15118-20 lets the vehicle give a reason when it ends a session: <c>EVTerminationCode</c>, a URN of
/// at most 80 characters, and <c>EVTerminationExplanation</c>, at most 160 characters, both in
/// <c>SessionStopReq</c>. The document defines no code yet and lets other documents define their own in
/// their own namespace. <see cref="TerminationCode"/> is ours until one is defined.
/// </para>
/// <para>
/// ISO 15118-2 has no such field. Its 2022 draft suggests, in a note to the metering-receipt clause, that a
/// vehicle that finds such a divergence may stop and keep an error entry of its own. A -2 vehicle
/// therefore stops the same way and keeps this record, and nothing of it goes on the wire.
/// </para>
/// <para>
/// <b>The explanation is the same text in C#, Kotlin and Swift</b>, because a recorded session holds the
/// vehicle's bytes and every port replays them. That is why it carries whole watt-hours only, rounded
/// half away from zero by hand rather than by each language's own rounding.
/// </para>
/// </remarks>
/// <param name="Reading">The station's reading that crossed the limit, paired with the vehicle's count.</param>
/// <param name="LimitWh">The difference that reading was allowed.</param>
public sealed record MeteringDeviation(StationReading Reading, double LimitWh)
{

    /// <summary>The <c>EVTerminationCode</c> a vehicle sends when it ends the charging over the meter.</summary>
    public const string TerminationCode = "urn:openchargingcloud:EVTerminationCode:MeteringDeviation";

    /// <summary>The <c>EVTerminationExplanation</c>: the four figures the decision rests on.</summary>
    public string Explanation => Explain(Reading.StationNetWh, Reading.VehicleWh, LimitWh);

    /// <summary>The station's figure against the vehicle's, their difference, and the limit it crossed,
    /// in whole watt-hours. At most 128 characters, inside the 160 the schema allows.</summary>
    public static string Explain(double stationNetWh, double vehicleWh, double limitWh)
        => string.Create(CultureInfo.InvariantCulture,
                         $"meter {Wh(stationNetWh)} Wh, vehicle {Wh(vehicleWh)} Wh, " +
                         $"difference {Wh(stationNetWh - vehicleWh)} Wh, beyond {Wh(limitWh)} Wh");

    /// <summary>Whole watt-hours, half away from zero. Spelled out so the ports round alike.</summary>
    public static long Wh(double value)
        => (long) (Math.Sign(value) * Math.Floor(Math.Abs(value) + 0.5));

}
