int n = int.Parse(args[0]);
int[] order = new int[n], p = new int[n], count = new int[n];
for (int i = 0; i < n; i++)
    order[i] = i;
int checksum = 0, most = 0, r = n;
bool even = true;
while (true)
{
    for (; r > 1; r--)
        count[r - 1] = r;
    for (int i = 0; i < n; i++)
        p[i] = order[i];
    int flips = 0;
    for (int first = p[0]; first != 0; first = p[0])
    {
        for (int low = 0, high = first; low < high; low++, high--)
            (p[low], p[high]) = (p[high], p[low]);
        flips++;
    }
    if (flips > most)
        most = flips;
    checksum += even ? flips : -flips;
    even = !even;
    while (true)
    {
        if (r == n)
        {
            Console.WriteLine(checksum);
            Console.WriteLine($"Pfannkuchen({n}) = {most}");
            return;
        }
        int start = order[0];
        for (int i = 0; i < r; i++)
            order[i] = order[i + 1];
        order[r] = start;
        if (--count[r] > 0)
            break;
        r++;
    }
}
