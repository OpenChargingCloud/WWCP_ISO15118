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

namespace cloud.charging.open.protocols.ISO15118.Simulation
{

    /// <summary>Why a charge loop stopped, or <see cref="Running"/> while it has not.</summary>
    public enum ChargeStop
    {
        /// <summary>Not finished — keep looping.</summary>
        Running,
        /// <summary>The battery reached 100 %.</summary>
        Full,
        /// <summary>The requested state of charge was reached.</summary>
        TargetSoC,
        /// <summary>The requested amount of energy has been delivered.</summary>
        TargetEnergy,
        /// <summary>The charging-time limit ran out.</summary>
        TimeLimit,
        /// <summary>The departure time arrived.</summary>
        Departure,
        /// <summary>The iteration ceiling was hit — a guard, not a goal.</summary>
        LoopLimit,
        /// <summary>The station told the vehicle to end the charging - EVSENotification Terminate.</summary>
        StationTerminated,
        /// <summary>The vehicle ended the charging because the station's meter strayed too far from its
        /// own count (<see cref="Metering.MeteringDeviation"/>).</summary>
        MeteringDeviation,
    }

    /// <summary>
    /// A battery filling up, and the goals that end a charging session.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>It runs on simulated time, and that is not a shortcut.</b> One charge-loop iteration stands for
    /// <see cref="Metering.ChargeLoopSample.Period"/> — one minute — which is the convention
    /// <see cref="Metering.EvMeter"/> already counts by, so a battery filled here and a meter reading
    /// compared against a station's are measuring the same process. A 60 kWh pack from 20 % at 11 kW is
    /// then some 260 iterations rather than four and a half hours.
    /// </para>
    /// <para>
    /// <b>It is charged from what was metered, not from what was asked for.</b> The caller feeds it the
    /// energy the meter counted for that iteration, so in DC the station's delivered current fills the
    /// pack and a station that gives less than requested is visible as a slower charge. The one thing
    /// this cannot model is the station giving more than the car allowed.
    /// </para>
    /// <para>
    /// <b>What it is not.</b> Linear: no constant-voltage taper above the usual 80 % knee, no
    /// temperature, no losses, no ageing. A real pack's last fifth takes disproportionately long and this
    /// one does not, so a run that ends "at 100 %" reports the arithmetic and not a charging curve. That
    /// matters for anything claiming a duration and not at all for a conformance run, which is what this
    /// is for.
    /// </para>
    /// </remarks>
    public sealed class EvBattery
    {

        /// <summary>A mainstream mid-size EV, and the default when only <c>--soc</c> or a goal is given.</summary>
        public const double DefaultCapacityKWh = 60.0;

        /// <summary>
        /// A ceiling on iterations, so a goal that cannot be reached — a station delivering nothing, a
        /// target above capacity — ends the run instead of hanging on a live counterparty.
        /// </summary>
        public const int DefaultMaxIterations = 5000;


        public EvBattery(double capacityKWh, double startSoCPercent)
        {
            if (capacityKWh <= 0)
                throw new ArgumentOutOfRangeException(nameof(capacityKWh), capacityKWh, "a battery has to hold something");
            if (startSoCPercent is < 0 or > 100)
                throw new ArgumentOutOfRangeException(nameof(startSoCPercent), startSoCPercent, "a state of charge is 0..100 %");

            CapacityWh = capacityKWh * 1000.0;
            StartSoC   = startSoCPercent;
            EnergyWh   = CapacityWh * startSoCPercent / 100.0;
        }

        /// <summary>Usable capacity, in watt-hours.</summary>
        public double CapacityWh { get; }

        /// <summary>The state of charge the session started at, in percent.</summary>
        public double StartSoC { get; }

        /// <summary>What the pack holds now, in watt-hours.</summary>
        public double EnergyWh { get; private set; }

        /// <summary>What has gone in since the session started, net of what went back out, in watt-hours.
        /// Negative once a discharging session has taken more than it gave, but never below what the pack
        /// held at the start.</summary>
        public double DeliveredWh { get; private set; }

        /// <summary>The state of charge now, in percent.</summary>
        public double SoC => 100.0 * EnergyWh / CapacityWh;

        /// <summary>Iterations run so far.</summary>
        public int Iterations { get; private set; }

        /// <summary>Simulated time spent charging.</summary>
        public TimeSpan Elapsed => Iterations * Metering.ChargeLoopSample.Period;


        /// <summary>Stop when the pack reaches this state of charge, in percent.</summary>
        public double? TargetSoC { get; init; }

        /// <summary>Stop when this much energy has been delivered, in watt-hours — <c>EAmount</c> in
        /// ISO 15118-2, <c>EVTargetEnergyRequest</c> in -20.</summary>
        public double? TargetEnergyWh { get; init; }

        /// <summary>Stop after this much simulated charging time.</summary>
        public TimeSpan? MaxDuration { get; init; }

        /// <summary>Stop when the departure time arrives — the same value the wire carries as
        /// <c>DepartureTime</c>, seconds from the session's anchor.</summary>
        public TimeSpan? DepartureIn { get; init; }

        /// <summary>
        /// The state of charge the driver needs to have when leaving, in percent.
        /// </summary>
        /// <remarks>
        /// <b>Not a stop condition, and deliberately not one.</b> A floor cannot extend a session — you
        /// cannot charge after you have driven off — so this neither prolongs the loop past a departure
        /// time nor past a charging-time limit. What it does is turn "the session ended" into "the session
        /// ended and the car had enough / did not", which is the question a driver actually asked and the
        /// one a scheduling station should be judged on. <see cref="Describe"/> says which.
        /// <para>
        /// It is declared as well as expected — see <see cref="MinimumNeededWh"/>. The -20 charge-loop
        /// request has no <c>MinimumSOC</c>, which is what this note used to say and read as if that were
        /// the end of it; the Dynamic ScheduleExchange request does, and the energy triple states the same
        /// need in watt-hours everywhere the loop carries it.
        /// </para>
        /// </remarks>
        public double? MinimumSoC { get; init; }

        /// <summary>Whether the minimum was asked for and missed. False when none was asked for.</summary>
        public bool MinimumSoCMissed => MinimumSoC is { } m && SoC < m;


        // ── the same goals, as the energy a request carries ────────────────────
        // -20 asks for three figures rather than one, and they are exactly the three questions a
        // scheduling station has to answer: how much do you want, how much can you still take, how much
        // do you actually need. All three shrink as the pack fills, because they are what is *left*.

        /// <summary>
        /// How much more this session is asking for, in watt-hours: what it takes to reach the nearest
        /// goal that names a quantity — a target state of charge, a target amount delivered, or simply a
        /// full pack. Never negative, and zero once the goal is met.
        /// </summary>
        /// <remarks>
        /// The time-based goals do not shorten this, and deliberately: what the car wants is not changed
        /// by having less time to get it. Reconciling the two is the station's job, which is what
        /// <c>DepartureTime</c> beside this figure is for.
        /// </remarks>
        public double EnergyNeededWh
        {
            get
            {
                var wanted = EnergyAcceptableWh;   // a full pack, the goal behind every other one
                if (TargetSoC      is { } s) wanted = Math.Min(wanted, Math.Max(0, CapacityWh * s / 100.0 - EnergyWh));
                if (TargetEnergyWh is { } e) wanted = Math.Min(wanted, Math.Max(0, e - DeliveredWh));
                return wanted;
            }
        }

        /// <summary>How much more the pack can physically take, in watt-hours — the ceiling on any
        /// request, whatever the goals say, and the figure a station may not plan above.</summary>
        public double EnergyAcceptableWh => Math.Max(0, CapacityWh - EnergyWh);

        /// <summary>
        /// How much more it takes to reach <see cref="MinimumSoC"/>, in watt-hours; zero when no minimum
        /// was asked for, or it is already met.
        /// </summary>
        /// <remarks>
        /// This is where the minimum reaches the wire. It is not a stop condition and cannot be one (see
        /// <see cref="MinimumSoC"/>), but a station scheduling a Dynamic session is owed it, and -20 has
        /// two places to put it: <c>EVMinimumEnergyRequest</c> in every request that carries the energy
        /// triple, and <c>MinimumSOC</c> in the Dynamic ScheduleExchange request, which — unlike the
        /// charge-loop request — does carry it EV-side.
        /// </remarks>
        public double MinimumNeededWh
            => MinimumSoC is { } m ? Math.Max(0, CapacityWh * m / 100.0 - EnergyWh) : 0;

        /// <summary>The power the car asks for, in watts. Zero means "whatever the station offers".</summary>
        public double RequestedPowerW { get; init; }

        /// <summary>
        /// Where constant-current charging ends and the taper begins, in percent. 100 disables it.
        /// </summary>
        /// <remarks>
        /// A lithium pack takes full current only to roughly four fifths, then the charger holds the
        /// voltage and the current falls away — which is why the last fifth takes as long as the first
        /// three. 80 % is the conventional knee and the value <c>DC_ChargeParameterDiscovery</c> declared
        /// as <c>TargetSOC</c> here before any of this existed.
        /// </remarks>
        public double TaperFromSoC { get; init; } = 80.0;

        /// <summary>
        /// The smallest fraction of the requested power the taper will still ask for.
        /// </summary>
        /// <remarks>
        /// Not cosmetic: a taper that reaches zero at exactly 100 % never fills the pack, and with the
        /// meter's whole-watt-hour rounding the session would grind to a halt short of full and only end
        /// at the iteration ceiling. Real chargers stop at a termination current for the same reason, so
        /// the floor is the physical behaviour as much as it is the guard.
        /// </remarks>
        public double TaperFloor { get; init; } = 0.05;

        /// <summary>
        /// What fraction of <see cref="RequestedPowerW"/> the car asks for at the current state of charge:
        /// 1 below the knee, falling linearly to <see cref="TaperFloor"/> at 100 %.
        /// </summary>
        /// <remarks>
        /// Linear, and that is a simplification worth naming — a real constant-voltage phase decays roughly
        /// exponentially. What this reproduces is the shape that matters for a charging session: full power
        /// to the knee, then progressively less, so time-to-100 % is no longer time-to-80 % scaled up.
        /// </remarks>
        public double PowerFactor
        {
            get
            {
                if (TaperFromSoC >= 100 || SoC <= TaperFromSoC)
                    return 1.0;

                var through = (100.0 - SoC) / (100.0 - TaperFromSoC);   // 1 at the knee, 0 at full
                return Math.Clamp(through, TaperFloor, 1.0);
            }
        }

        /// <summary>The iteration ceiling; see <see cref="DefaultMaxIterations"/>.</summary>
        public int MaxIterations { get; init; } = DefaultMaxIterations;


        /// <summary>
        /// Counts one iteration and the energy it delivered. Charge is clamped at capacity — a pack does
        /// not take more than it holds, and a station that keeps pushing is simply not counted.
        /// </summary>
        public void Add(double wattHours)
        {
            Iterations++;

            if (wattHours > 0)
            {
                var accepted = Math.Min(wattHours, CapacityWh - EnergyWh);
                EnergyWh    += accepted;
                DeliveredWh += accepted;
            }
            else
            {
                // Negative is a bidirectional session exporting: the pack goes down, and down to empty.
                // Counted as what the pack released, like the charging side above, and not as what the
                // station asked for: against EVerest's exporting station a pack starting at 30 kWh ended
                // at 0 % having "delivered" -38.86 kWh, energy it never held.
                var released = Math.Min(-wattHours, EnergyWh);
                EnergyWh    -= released;
                DeliveredWh -= released;
            }
        }

        /// <summary>
        /// Whether the pack has anything left to give back. A bidirectional car states its discharge limits
        /// as zero once this is false, so the station has nothing it may take.
        /// </summary>
        /// <remarks>
        /// The same 0.5 Wh tolerance as <see cref="ChargeStop.Full"/> at the other end: the meter counts
        /// whole watt-hours, so a pack emptied by it lands next to zero and never exactly on it. Not a
        /// stop condition. An empty pack in a bidirectional session can still be charged, and ending the
        /// session is the station's call.
        /// </remarks>
        public bool CanDischarge => EnergyWh > 0.5;

        /// <summary>
        /// Whether a goal has been met, and which. Evaluated in the order a driver would care about:
        /// a full battery ends the session whatever else was asked for.
        /// </summary>
        public ChargeStop Stop
        {
            get
            {
                // 0.5 Wh rather than exact equality: the meter counts whole watt-hours, so a pack filled by
                // it lands next to capacity and never precisely on it.
                if (EnergyWh >= CapacityWh - 0.5)               return ChargeStop.Full;
                if (TargetSoC      is { } s && SoC >= s)        return ChargeStop.TargetSoC;
                if (TargetEnergyWh is { } e && DeliveredWh >= e) return ChargeStop.TargetEnergy;
                if (MaxDuration    is { } d && Elapsed >= d)    return ChargeStop.TimeLimit;
                if (DepartureIn    is { } t && Elapsed >= t)    return ChargeStop.Departure;
                if (Iterations >= MaxIterations)                return ChargeStop.LoopLimit;
                return ChargeStop.Running;
            }
        }

        /// <summary>One line for the console: where the pack ended up and why it stopped.</summary>
        /// <remarks>
        /// Its numbers are written with a point whatever the culture of the machine, as the switches they
        /// came from are read: on a German Windows it said "Battery: 50,5 % of 60,5 kWh".
        /// </remarks>
        public string Describe(ChargeStop stop)
            => string.Create(CultureInfo.InvariantCulture,
                             $"Battery: {SoC:F1} % of {CapacityWh / 1000:F1} kWh " +
                             $"(started at {StartSoC:F1} %, {DeliveredWh / 1000:F2} kWh delivered) " +
                             $"after {Elapsed.TotalMinutes:F0} min simulated in {Iterations} iteration(s) — ") +
               stop switch
               {
                   ChargeStop.Full         => "full.",
                   ChargeStop.TargetSoC    => string.Create(CultureInfo.InvariantCulture, $"target {TargetSoC:F0} % reached."),
                   ChargeStop.TargetEnergy => string.Create(CultureInfo.InvariantCulture, $"target {TargetEnergyWh / 1000:F1} kWh delivered."),
                   ChargeStop.TimeLimit    => "charging-time limit reached.",
                   ChargeStop.Departure    => "departure time reached.",
                   ChargeStop.LoopLimit    => string.Create(CultureInfo.InvariantCulture, $"stopped at the {MaxIterations}-iteration ceiling — the goal was not reachable."),
                   ChargeStop.StationTerminated => "the station told it to end the charging.",
                   ChargeStop.MeteringDeviation => "it ended the charging: the station's meter strayed too far from its own count.",
                   _                       => "still running.",
               }
             + (MinimumSoC is { } m
                    ? MinimumSoCMissed
                          ? string.Create(CultureInfo.InvariantCulture, $" NOT ENOUGH: {m:F0} % was asked for and the car leaves at {SoC:F1} %.")
                          : string.Create(CultureInfo.InvariantCulture, $" The {m:F0} % minimum was met.")
                    : "");

    }

}
