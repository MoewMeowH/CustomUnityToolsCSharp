"""Stands in for codegraph serve --mcp so wrap.py can be tried while the real index is busy."""
import json, sys
sys.stdin.reconfigure(encoding='utf-8')
sys.stdout.reconfigure(encoding='utf-8')
for line in sys.stdin:
    m = json.loads(line)
    if m.get('method') == 'tools/list':
        r = {'tools': [{'name': 'codegraph_explore', 'description': 'Explore code.'}]}
    else:
        q = m['params']['arguments'].get('query', '')
        r = {'content': [{'type': 'text', 'text': f'(fake explore for {q})'}]}
    print(json.dumps({'jsonrpc': '2.0', 'id': m['id'], 'result': r}, ensure_ascii=False), flush=True)
