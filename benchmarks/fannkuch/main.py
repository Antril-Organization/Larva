import sys


def fannkuch(n):
    order = list(range(n))
    count = [0] * n
    checksum = most = 0
    even = True
    r = n
    while True:
        while r > 1:
            count[r - 1] = r
            r -= 1
        p = order[:]
        flips = 0
        first = p[0]
        while first:
            p[:first + 1] = p[first::-1]
            flips += 1
            first = p[0]
        if flips > most:
            most = flips
        checksum += flips if even else -flips
        even = not even
        while True:
            if r == n:
                return checksum, most
            order.insert(r, order.pop(0))
            count[r] -= 1
            if count[r] > 0:
                break
            r += 1


size = int(sys.argv[1])
total, longest = fannkuch(size)
print(total)
print(f"Pfannkuchen({size}) = {longest}")
