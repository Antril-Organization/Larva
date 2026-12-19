using System.Globalization;

int n = int.Parse(args[0]);
double[] u = new double[n], v = new double[n], t = new double[n];
Array.Fill(u, 1.0);
for (int k = 0; k < 10; k++)
{
    Times(u, t, false);
    Times(t, v, true);
    Times(v, t, false);
    Times(t, u, true);
}
double uv = 0, vv = 0;
for (int i = 0; i < n; i++)
{
    uv += u[i] * v[i];
    vv += v[i] * v[i];
}
Console.WriteLine(Math.Sqrt(uv / vv).ToString("F9", CultureInfo.InvariantCulture));

static double A(int i, int j) => 1.0 / ((i + j) * (i + j + 1) / 2 + i + 1);

static void Times(double[] v, double[] result, bool transposed)
{
    for (int i = 0; i < v.Length; i++)
    {
        double sum = 0;
        for (int j = 0; j < v.Length; j++)
            sum += (transposed ? A(j, i) : A(i, j)) * v[j];
        result[i] = sum;
    }
}
