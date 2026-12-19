using System.Globalization;

const double SolarMass = 4 * Math.PI * Math.PI, Year = 365.24;
// The Sun, Jupiter, Saturn, Uranus and Neptune.
Body[] bodies =
[
    new(0, 0, 0, 0, 0, 0, SolarMass),
    new(4.841431442464721, -1.1603200440274284, -0.10362204447112311, 0.001660076642744037 * Year, 0.007699011184197404 * Year, -6.90460016972063e-05 * Year, 0.0009547919384243266 * SolarMass),
    new(8.34336671824458, 4.124798564124305, -0.4035234171143214, -0.0027674251072641104 * Year, 0.004998528012349172 * Year, 2.3041729757376393e-05 * Year, 0.0002858859806661308 * SolarMass),
    new(12.894369562139131, -15.111151401698631, -0.22330757889265573, 0.002964601375647616 * Year, 0.0023784717395948095 * Year, -2.9658956854023756e-05 * Year, 4.366244043351563e-05 * SolarMass),
    new(15.379697114850917, -25.919314609987964, 0.17925877295037118, 0.0026806777249038932 * Year, 0.001628241700382423 * Year, -9.515922545197159e-05 * Year, 5.1513890204661145e-05 * SolarMass),
];
int steps = int.Parse(args[0]);
double px = 0, py = 0, pz = 0;
foreach (var b in bodies)
{
    px += b.Vx * b.Mass;
    py += b.Vy * b.Mass;
    pz += b.Vz * b.Mass;
}
bodies[0].Vx = -px / SolarMass;
bodies[0].Vy = -py / SolarMass;
bodies[0].Vz = -pz / SolarMass;
Console.WriteLine(Energy(bodies).ToString("F9", CultureInfo.InvariantCulture));
for (int i = 0; i < steps; i++)
    Advance(bodies, 0.01);
Console.WriteLine(Energy(bodies).ToString("F9", CultureInfo.InvariantCulture));

static double Energy(Body[] bodies)
{
    double e = 0;
    for (int i = 0; i < bodies.Length; i++)
    {
        var b = bodies[i];
        e += 0.5 * b.Mass * (b.Vx * b.Vx + b.Vy * b.Vy + b.Vz * b.Vz);
        for (int j = i + 1; j < bodies.Length; j++)
        {
            var o = bodies[j];
            double dx = b.X - o.X, dy = b.Y - o.Y, dz = b.Z - o.Z;
            e -= b.Mass * o.Mass / Math.Sqrt(dx * dx + dy * dy + dz * dz);
        }
    }
    return e;
}

static void Advance(Body[] bodies, double dt)
{
    for (int i = 0; i < bodies.Length; i++)
    {
        var b = bodies[i];
        for (int j = i + 1; j < bodies.Length; j++)
        {
            var o = bodies[j];
            double dx = b.X - o.X, dy = b.Y - o.Y, dz = b.Z - o.Z;
            double square = dx * dx + dy * dy + dz * dz;
            double mag = dt / (square * Math.Sqrt(square));
            b.Vx -= dx * o.Mass * mag;
            b.Vy -= dy * o.Mass * mag;
            b.Vz -= dz * o.Mass * mag;
            o.Vx += dx * b.Mass * mag;
            o.Vy += dy * b.Mass * mag;
            o.Vz += dz * b.Mass * mag;
        }
    }
    foreach (var b in bodies)
    {
        b.X += dt * b.Vx;
        b.Y += dt * b.Vy;
        b.Z += dt * b.Vz;
    }
}

sealed class Body(double x, double y, double z, double vx, double vy, double vz, double mass)
{
    public double X = x, Y = y, Z = z, Vx = vx, Vy = vy, Vz = vz, Mass = mass;
}
