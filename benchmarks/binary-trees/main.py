import sys


class Node:
    __slots__ = ("left", "right")


def make(depth):
    node = Node()
    node.left = make(depth - 1) if depth > 0 else None
    node.right = make(depth - 1) if depth > 0 else None
    return node


def check(node):
    return 1 if node.left is None else 1 + check(node.left) + check(node.right)


limit = int(sys.argv[1])
print(f"stretch tree of depth {limit + 1} check: {check(make(limit + 1))}")
kept = make(limit)
for depth in range(4, limit + 1, 4):
    trees = 1 << (limit - depth + 4)
    print(f"{trees} trees of depth {depth} check: {sum(check(make(depth)) for _ in range(trees))}")
print(f"long lived tree of depth {limit} check: {check(kept)}")
