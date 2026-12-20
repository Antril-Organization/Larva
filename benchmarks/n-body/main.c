#include <math.h>
#include <stdio.h>
#include <stdlib.h>

#define PI 3.141592653589793
#define SOLAR_MASS (4 * PI * PI)
#define YEAR 365.24
#define COUNT 5

typedef struct { double x, y, z, vx, vy, vz, mass; } Body;

/* The Sun, Jupiter, Saturn, Uranus and Neptune. */
static Body bodies[COUNT] = {
    { 0, 0, 0, 0, 0, 0, SOLAR_MASS },
    { 4.841431442464721, -1.1603200440274284, -0.10362204447112311, 0.001660076642744037 * YEAR, 0.007699011184197404 * YEAR, -6.90460016972063e-05 * YEAR, 0.0009547919384243266 * SOLAR_MASS },
    { 8.34336671824458, 4.124798564124305, -0.4035234171143214, -0.0027674251072641104 * YEAR, 0.004998528012349172 * YEAR, 2.3041729757376393e-05 * YEAR, 0.0002858859806661308 * SOLAR_MASS },
    { 12.894369562139131, -15.111151401698631, -0.22330757889265573, 0.002964601375647616 * YEAR, 0.0023784717395948095 * YEAR, -2.9658956854023756e-05 * YEAR, 4.366244043351563e-05 * SOLAR_MASS },
    { 15.379697114850917, -25.919314609987964, 0.17925877295037118, 0.0026806777249038932 * YEAR, 0.001628241700382423 * YEAR, -9.515922545197159e-05 * YEAR, 5.1513890204661145e-05 * SOLAR_MASS },
};

static double energy(void)
{
    double e = 0;
    for (int i = 0; i < COUNT; i++)
    {
        const Body *b = &bodies[i];
        e += 0.5 * b->mass * (b->vx * b->vx + b->vy * b->vy + b->vz * b->vz);
        for (int j = i + 1; j < COUNT; j++)
        {
            const Body *o = &bodies[j];
            double dx = b->x - o->x, dy = b->y - o->y, dz = b->z - o->z;
            e -= b->mass * o->mass / sqrt(dx * dx + dy * dy + dz * dz);
        }
    }
    return e;
}

static void advance(double dt)
{
    for (int i = 0; i < COUNT; i++)
    {
        Body *b = &bodies[i];
        for (int j = i + 1; j < COUNT; j++)
        {
            Body *o = &bodies[j];
            double dx = b->x - o->x, dy = b->y - o->y, dz = b->z - o->z;
            double square = dx * dx + dy * dy + dz * dz;
            double mag = dt / (square * sqrt(square));
            b->vx -= dx * o->mass * mag;
            b->vy -= dy * o->mass * mag;
            b->vz -= dz * o->mass * mag;
            o->vx += dx * b->mass * mag;
            o->vy += dy * b->mass * mag;
            o->vz += dz * b->mass * mag;
        }
    }
    for (int i = 0; i < COUNT; i++)
    {
        Body *b = &bodies[i];
        b->x += dt * b->vx;
        b->y += dt * b->vy;
        b->z += dt * b->vz;
    }
}

int main(int argc, char **argv)
{
    int steps = atoi(argv[1]);
    double px = 0, py = 0, pz = 0;
    for (int i = 0; i < COUNT; i++)
    {
        px += bodies[i].vx * bodies[i].mass;
        py += bodies[i].vy * bodies[i].mass;
        pz += bodies[i].vz * bodies[i].mass;
    }
    bodies[0].vx = -px / SOLAR_MASS;
    bodies[0].vy = -py / SOLAR_MASS;
    bodies[0].vz = -pz / SOLAR_MASS;
    printf("%.9f\n", energy());
    for (int i = 0; i < steps; i++)
        advance(0.01);
    printf("%.9f\n", energy());
    return 0;
}
