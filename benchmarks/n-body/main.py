import math
import sys

SOLAR_MASS = 4 * math.pi * math.pi
YEAR = 365.24


class Body:
    __slots__ = ("x", "y", "z", "vx", "vy", "vz", "mass")

    def __init__(self, x, y, z, vx, vy, vz, mass):
        self.x, self.y, self.z = x, y, z
        self.vx, self.vy, self.vz = vx * YEAR, vy * YEAR, vz * YEAR
        self.mass = mass * SOLAR_MASS


def energy(bodies):
    e = 0.0
    for i, b in enumerate(bodies):
        e += 0.5 * b.mass * (b.vx * b.vx + b.vy * b.vy + b.vz * b.vz)
        for o in bodies[i + 1:]:
            dx, dy, dz = b.x - o.x, b.y - o.y, b.z - o.z
            e -= b.mass * o.mass / math.sqrt(dx * dx + dy * dy + dz * dz)
    return e


def advance(bodies, pairs, dt, steps):
    sqrt = math.sqrt
    for _ in range(steps):
        for b, o in pairs:
            dx = b.x - o.x
            dy = b.y - o.y
            dz = b.z - o.z
            square = dx * dx + dy * dy + dz * dz
            mag = dt / (square * sqrt(square))
            bm = b.mass * mag
            om = o.mass * mag
            b.vx -= dx * om
            b.vy -= dy * om
            b.vz -= dz * om
            o.vx += dx * bm
            o.vy += dy * bm
            o.vz += dz * bm
        for b in bodies:
            b.x += dt * b.vx
            b.y += dt * b.vy
            b.z += dt * b.vz


# The Sun, Jupiter, Saturn, Uranus and Neptune.
system = [
    Body(0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 1.0),
    Body(4.841431442464721, -1.1603200440274284, -0.10362204447112311, 0.001660076642744037, 0.007699011184197404, -6.90460016972063e-05, 0.0009547919384243266),
    Body(8.34336671824458, 4.124798564124305, -0.4035234171143214, -0.0027674251072641104, 0.004998528012349172, 2.3041729757376393e-05, 0.0002858859806661308),
    Body(12.894369562139131, -15.111151401698631, -0.22330757889265573, 0.002964601375647616, 0.0023784717395948095, -2.9658956854023756e-05, 4.366244043351563e-05),
    Body(15.379697114850917, -25.919314609987964, 0.17925877295037118, 0.0026806777249038932, 0.001628241700382423, -9.515922545197159e-05, 5.1513890204661145e-05),
]
sun = system[0]
sun.vx = -sum(b.vx * b.mass for b in system) / SOLAR_MASS
sun.vy = -sum(b.vy * b.mass for b in system) / SOLAR_MASS
sun.vz = -sum(b.vz * b.mass for b in system) / SOLAR_MASS
print(f"{energy(system):.9f}")
advance(system, [(b, o) for i, b in enumerate(system) for o in system[i + 1:]], 0.01, int(sys.argv[1]))
print(f"{energy(system):.9f}")
