import math
import sys


def a(i, j):
    return 1.0 / ((i + j) * (i + j + 1) // 2 + i + 1)


def times(v, transposed):
    span = range(len(v))
    if transposed:
        return [sum(a(j, i) * v[j] for j in span) for i in span]
    return [sum(a(i, j) * v[j] for j in span) for i in span]


u = [1.0] * int(sys.argv[1])
for _ in range(10):
    v = times(times(u, False), True)
    u = times(times(v, False), True)
print(f"{math.sqrt(sum(x * y for x, y in zip(u, v)) / sum(y * y for y in v)):.9f}")
