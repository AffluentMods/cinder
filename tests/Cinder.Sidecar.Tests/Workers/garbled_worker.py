# Answers the first request with a line that is not JSON and every later one correctly.
import json
import sys

first = True
for line in sys.stdin:
    if first:
        sys.stdout.write('{"jsonrpc":"2.0","id":1,"result":"cut off\n')
        first = False
    else:
        sys.stdout.write(json.dumps({"jsonrpc": "2.0", "id": json.loads(line)["id"], "result": "ok"}) + "\n")
    sys.stdout.flush()
