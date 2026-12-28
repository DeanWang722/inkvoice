"""Ridge model for the ink renderer, ported from windows/InkWave.cs:157-234.

InkWave samples four 193-point curves (main ridge plus three secondary
ribbons) and drives them with a speaking phase rate and a cascaded volume
filter. This port keeps that math identical; Ridge.update() reports whether
the C# code would fire its private Burst() (InkWave.cs:233) so the caller
can aim its own flying ink with crest and sample(). Inputs follow the
InkWave.Draw contract: peak and accent arrive in [0, 1] and dt is already
clamped to [0, .10] (InkWave.cs:394-396). The unused rhythm parameter of
UpdateRidge (InkWave.cs:186) is dropped - the body never reads it.
"""
import math

# Baseline and wave amplitude 1.30; the soft knee keeps crests inside the
# 150px canvas. (InkWave.cs:33-39)
Floor = 75.0
WaveGain = 1.30
PeakKnee = 60.0
PeakLimit = 72.0
# Phase-rate envelope: constant 2.1 while speaking, held through pauses up
# to 0.22 s and eased down with a slow 0.85 s time constant on longer
# pauses. The whole-band roll advances at 1.18x the phase rate.
# (InkWave.cs:40-43)
VoiceOmega = 2.1
RollRatio = 1.18
PauseHold = 0.22
OmegaFall = 0.85
# Carrier wavenumbers (radians per unit u, = 2*pi*periods): the main crest
# travels as a 4.6-period wave; the ribbons braid at 6.9 / 9.2 / 11.5
# periods in alternating directions. Their phase speeds (multiples of the
# main rate) are 1 / 1.2 / 1.35. (InkWave.cs:44-50)
MainWave = 2 * math.pi * 4.6
Sub1Wave = 2 * math.pi * 6.9
Sub2Wave = 2 * math.pi * 9.2
Sub3Wave = 2 * math.pi * 11.5
Sub1Rate = 1.00
Sub2Rate = 1.20
Sub3Rate = 1.35
# Volume: two cascaded low-pass stages (fast vu for onset detection, slower
# vol driving the wave); release constants 0.10/0.18 s bring the cascade flat
# within about one second. (InkWave.cs:51-54)
FastRise = 0.08
FastFall = 0.10
SlowRise = 0.14
SlowFall = 0.18


def unit(x):
    """NaN-safe clamp to [0, 1] (InkWave.cs:157-160)."""
    return 0 if math.isnan(x) else max(0, min(1, x))


def envelope(u):
    # E = sin(pi*u)^1.72: envelope, zero at both ends (edge fade-out).
    # (InkWave.cs:162-167)
    s = math.sin(math.pi * u)
    return 0 if s <= 0 else s ** 1.72


def soft_peak(h):
    # Soft knee above PeakKnee: crests asymptote to PeakLimit so the wave
    # never clips the 150px canvas (baseline 75, tight band +-2.2).
    # (InkWave.cs:169-177)
    over = abs(h) - PeakKnee
    if over <= 0:
        return h
    room = PeakLimit - PeakKnee
    return (1 if h > 0 else -1) * (PeakKnee + room * math.tanh(over / room))


def sample(curve, u):
    """Sample a 193-point curve at unit position u (InkWave.cs:179-184)."""
    x = 192 * unit(u)
    i = min(191, int(x))
    return curve[i] + (curve[i + 1] - curve[i]) * (x - i)


class Ridge:
    """Four 193-point curves plus the phase and volume state behind them.

    curves holds the four groups: curves[0] is the main ridge (crest is
    tracked there), curves[1..3] the secondary ribbons. omega/flow/roll
    carry the travelling phase and band roll, vol/gather the smoothed
    volume and pause pull, crest the unit position of the dominant peak.
    """

    def __init__(self):
        # Freshly Begun state for the ridge fields (InkWave.cs:101-106):
        # curves flat at Floor, cascade empty, quiet armed, crest centered.
        self.curves = [[Floor] * 193 for _ in range(4)]
        self.omega = 0.0
        self.flow = 0.0
        self.roll = 0.0
        self.vol = 0.0
        self.gather = 0.0
        self.crest = 0.5
        self.vu = 0.0
        self.quiet = 1.0
        self.last_onset = -1.0
        self.previous_accent = 0.0

    def update(self, now, dt, peak, accent):
        """Advance the curves by dt seconds; return True when Burst fires."""
        ridge, ribbon1, ribbon2, ribbon3 = self.curves
        level = (peak / (peak + .10)) ** .62
        rise = level > .12 and level > self.vu * 1.35
        self.quiet = 0 if peak > 0 else self.quiet + dt
        if peak > 0 or self.quiet > .08:
            self.vu += (level - self.vu) * (1 - math.exp(
                -dt / (FastRise if level > self.vu else FastFall)))
        self.vol += (self.vu - self.vol) * (1 - math.exp(
            -dt / (SlowRise if self.vu > self.vol else SlowFall)))
        pull = 1 if self.quiet <= PauseHold else 0
        self.gather += (pull - self.gather) * (1 - math.exp(
            -dt / (.045 if pull > 0 else .34)))
        onset = (peak > 0 and now - self.last_onset >= .12 and
                 (self.last_onset < 0 or
                  accent > self.previous_accent + .03 or rise))
        self.previous_accent = accent
        if onset:
            self.last_onset = now
        if pull > 0:
            self.omega += (VoiceOmega - self.omega) * (1 - math.exp(-dt / .12))
        else:
            self.omega *= math.exp(-dt / OmegaFall)
        self.flow += self.omega * dt
        self.roll += RollRatio * self.omega * dt
        amp = WaveGain * self.vol
        t = self.flow
        crest_index = 96
        crest_dev = 0.0
        for i in range(len(ridge)):
            u = i / 192.0
            e = envelope(u)
            # Main crest: a 4.6-period travelling carrier with sharpened
            # peaks (cos + .30*cos2 lifts crests to 1.0 while troughs stay
            # at -.54, so the main crest dominates), under a slower
            # travelling group (1 +-.34) that keeps one clear dominant peak
            # moving with the wave. (InkWave.cs:210-220)
            w = MainWave * (u - .5) - t + .22 * math.sin(9 * u - 2 * t + 1.15)
            focus = u - .5 - .115 * math.sin(.31 * t)
            group = .88 + .55 * math.exp(-48 * focus * focus)
            shape = (math.cos(w) + .30 * math.cos(2 * w)) / 1.30
            ridge[i] = Floor + soft_peak(amp * -50 * e * shape * group
                                         * (1 + .07 * math.sin(2 * t - 6 * u + 3)))
            # Secondary ribbons: distinct wavelengths, alternating travel
            # directions and their own phase rates, so the three waves braid
            # through the main crest and each other without blurring.
            # (InkWave.cs:221-228)
            ribbon1[i] = Floor + soft_peak(amp * 30 * e * math.sin(
                Sub1Wave * (u - .31) + Sub1Rate * t + .28 * math.cos(9 * u - .8 * t)))
            ribbon2[i] = Floor + soft_peak(amp * 18 * e * math.cos(
                Sub2Wave * (u - .62) - Sub2Rate * t + .9 + .35 * math.sin(8 * u + t)))
            ribbon3[i] = Floor + soft_peak(amp * 12.5 * e * math.sin(
                Sub3Wave * (u - .18) + Sub3Rate * t - .6))
            dev = abs(ridge[i] - Floor)
            if dev > crest_dev:
                crest_dev = dev
                crest_index = i
        self.crest = crest_index / 192.0
        # InkWave.cs:233 fires Burst(now, accent) here; the caller owns the
        # spray, so report the condition instead.
        return bool(onset and accent >= .55)
