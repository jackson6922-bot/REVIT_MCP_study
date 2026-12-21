// Usage: node rv.cjs <command> '<json params>' [timeoutSec]  -> prints Data JSON
const WebSocket = require('ws');
const [cmd, p = '{}', t = '120'] = process.argv.slice(2);
const params = p.startsWith('@') ? JSON.parse(require('fs').readFileSync(p.slice(1), 'utf8')) : JSON.parse(p);
const ws = new WebSocket('ws://localhost:8964/?client=claude-cli');
const id = 'cli_' + Date.now();
const timer = setTimeout(() => { console.error('TIMEOUT'); process.exit(2); }, (+t) * 1000);
ws.on('open', () => ws.send(JSON.stringify({ CommandName: cmd, Parameters: params, RequestId: id })));
ws.on('message', d => {
  const r = JSON.parse(d.toString());
  if (r.RequestId !== id) return;
  clearTimeout(timer);
  if (!r.Success) { console.error('ERROR: ' + r.Error); process.exitCode = 1; }
  else console.log(JSON.stringify(r.Data, null, 1));
  ws.close();
});
ws.on('error', e => { console.error('WS ERROR', e.message); process.exit(3); });
