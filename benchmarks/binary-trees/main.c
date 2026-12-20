#include <stdio.h>
#include <stdlib.h>

typedef struct Node { struct Node *left, *right; } Node;

static Node *make(int depth)
{
    Node *node = malloc(sizeof(Node));
    node->left = depth > 0 ? make(depth - 1) : NULL;
    node->right = depth > 0 ? make(depth - 1) : NULL;
    return node;
}

static int check(const Node *node) { return node->left ? 1 + check(node->left) + check(node->right) : 1; }

static void drop(Node *node)
{
    if (node->left) { drop(node->left); drop(node->right); }
    free(node);
}

static int once(int depth)
{
    Node *node = make(depth);
    int count = check(node);
    drop(node);
    return count;
}

int main(int argc, char **argv)
{
    int max = atoi(argv[1]);
    printf("stretch tree of depth %d check: %d\n", max + 1, once(max + 1));
    Node *kept = make(max);
    for (int depth = 4; depth <= max; depth += 4)
    {
        int trees = 1 << (max - depth + 4), count = 0;
        for (int i = 0; i < trees; i++)
            count += once(depth);
        printf("%d trees of depth %d check: %d\n", trees, depth, count);
    }
    printf("long lived tree of depth %d check: %d\n", max, check(kept));
    drop(kept);
    return 0;
}
