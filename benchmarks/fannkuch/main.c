#include <stdio.h>
#include <stdlib.h>

int main(int argc, char **argv)
{
    int n = atoi(argv[1]);
    int *order = malloc(n * sizeof(int)), *p = malloc(n * sizeof(int)), *count = malloc(n * sizeof(int));
    for (int i = 0; i < n; i++)
        order[i] = i;
    int checksum = 0, most = 0, even = 1, r = n;
    for (;;)
    {
        for (; r > 1; r--)
            count[r - 1] = r;
        for (int i = 0; i < n; i++)
            p[i] = order[i];
        int flips = 0;
        for (int first = p[0]; first != 0; first = p[0])
        {
            for (int low = 0, high = first; low < high; low++, high--)
            {
                int t = p[low];
                p[low] = p[high];
                p[high] = t;
            }
            flips++;
        }
        if (flips > most)
            most = flips;
        checksum += even ? flips : -flips;
        even = !even;
        for (;;)
        {
            if (r == n)
            {
                printf("%d\nPfannkuchen(%d) = %d\n", checksum, n, most);
                return 0;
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
}
