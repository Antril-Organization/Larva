import json
import sys

items = []
seed = 42
for i in range(int(sys.argv[1])):
    scores = []
    for _ in range(5):
        seed = (seed * 1103515245 + 12345) & 2147483647
        scores.append(seed % 1000)
    items.append({"id": i, "name": f'item "{i}"', "active": i % 3 == 0, "scores": scores})
text = json.dumps(items, separators=(",", ":"))
total = 0
for _ in range(3):
    read = json.loads(text)
    for item in read:
        if item["active"]:
            total += item["id"]
        total += sum(item["scores"]) + len(item["name"])
    text = json.dumps(read, separators=(",", ":"))
print(len(text), total)
