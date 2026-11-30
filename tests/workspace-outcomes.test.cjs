const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const {test} = require('node:test');

function workspace(action) {
  const html = fs.readFileSync(path.join(__dirname, '../src/Lidarr.Plugin.AIImport/Ui/ai-import.html'), 'utf8');
  const script = html.split('<script>').at(-1).split('</script>')[0];
  function node() {
    return {children: [], classList: {toggle() {}}, setAttribute() {}, addEventListener() {},
      appendChild(child) { this.children.push(child); }, replaceChildren(...children) { this.children = children; }};
  }
  const nodes = new Map();
  const document = {createElement: node, createTextNode: text => ({textContent: text}), getElementById(id) {
    if (!nodes.has(id)) nodes.set(id, node());
    return nodes.get(id);
  }};
  const context = {document, location: {pathname: '/workspace', hash: '#imported'}, window: {history: {replaceState() {}}}, action};
  vm.runInNewContext(script.replace('  initialize();', `  action = globalThis.action;
    globalThis.workspace = {renderDiscoveryResult, renderActivityAnalysis, loadHistory, activateTab,
      connect() { provider = {}; }};`), context);
  return {...context.workspace, document};
}

function texts(el) { return [el.textContent, ...el.children.flatMap(texts)].filter(Boolean); }

test('a completed scan shows the attempted album outcome and does not imply another match was imported', () => {
  const ui = workspace();
  const match = analysisId => ({analysisId, title: analysisId, proposal: {status: 'proposed'}});
  const message = 'YOLO import approval-failed: source changed';
  ui.renderDiscoveryResult({analyses: [match('A'), match('B')], diagnostics: [{downloadId: 'A', message}]});
  const cards = ui.document.getElementById('activity').children.slice(-2);
  assert.ok(texts(cards[0]).includes(message));
  assert.ok(texts(cards[1]).includes('Matched · no import recorded'));
  assert.ok(!texts(cards[1]).includes(message));
  assert.ok(texts(ui.renderActivityAnalysis(match('B'))).includes('Match found'));
});

test('opening Imported reloads read-only history and an older response cannot overwrite it', async () => {
  const requests = [];
  const ui = workspace(name => new Promise(resolve => requests.push({name, resolve})));
  ui.connect();
  const earlier = ui.loadHistory();
  ui.activateTab('imported');
  assert.deepEqual(requests.map(r => r.name), ['history', 'history']);
  requests[1].resolve([]);
  await new Promise(resolve => setImmediate(resolve));
  requests[0].resolve([{state: 'succeeded'}]);
  await earlier;
  assert.equal(ui.document.getElementById('imported-count').textContent, '0');
});
