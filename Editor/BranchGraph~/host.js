// FlexLab → Branches: stands in for VS Code under Branch Storyline's page (its media/ and src/graph/, served as they are by
// BranchGraph.cs). Unity runs the git commands (/snapshot); the graph is built here by the extension's own buildGraph.
// View only: the context menu's actions answer that they run in VS Code or Rider.
(() => {
  const base = location.pathname.replace(/\/[^/]*$/, '');   // "/<token>"
  const key = 'flexlab.branches.';
  const modules = ['entities', 'parse', 'lanes', 'evidence', 'squash', 'rules', 'build'];
  const sources = {};
  const ready = Promise.all(modules.map(m => fetch(`${base}/src/graph/${m}.js`).then(r => {
    if (!r.ok) throw new Error(`the extension has no src/graph/${m}.js`);
    return r.text();
  }).then(t => { sources[m] = t; })));
  const loaded = {};
  // the extension's graph modules are CommonJS: a require for them alone
  function require(name) {
    const m = name.replace(/^\.\//, '').replace(/\.js$/, '');
    if (loaded[m]) return loaded[m].exports;
    if (!(m in sources)) throw new Error(`the graph code needs ${name}, which isn't served`);
    const module = loaded[m] = { exports: {} };
    new Function('module', 'exports', 'require', `${sources[m]}\n//# sourceURL=graph/${m}.js`)(module, module.exports, require);
    return module.exports;
  }

  const toPage = msg => window.postMessage(msg, '*');
  let days = 14, shown = '', working = false;

  async function load(d, fetchFirst, keepScroll) {
    if (d) days = d;
    working = true;
    toPage({ type: 'busy', label: fetchFirst ? 'git fetch --all…' : 'Updating the graph…' });
    let error = null;
    try {
      await ready;
      const r = await fetch(`${base}/snapshot?days=${days}${fetchFirst ? '&fetch=1' : ''}`);
      const j = await r.json();
      if (j.error) throw new Error(j.error);
      const { view } = require('build').buildGraph(j.snapshot, j.trunk);
      shown = j.fingerprint;
      document.title = `Branches — ${j.repo}`;
      toPage({ type: 'graph', keepScroll, data: { repo: j.repo, days, ...view, hidden: JSON.parse(localStorage.getItem(key + 'hidden') || '[]'), pinning: false } });
    } catch (e) {
      error = e instanceof Error ? e.message : String(e);
    } finally {
      working = false;
      toPage({ type: 'busy', label: null });
      if (error) toPage({ type: 'error', message: error.includes('Failed to fetch') ? 'Unity is not answering (reloading scripts, or closed). It goes on by itself when Unity is back.' : error });
    }
  }

  // like VS Code's watcher: a new commit, branch, checkout or fetch from anywhere shows up by itself
  setInterval(async () => {
    if (working || !shown || document.hidden) return;
    try {
      const r = await fetch(`${base}/fingerprint`);
      if (r.ok && (await r.text()) !== shown) load(days, false, true);
    } catch { }   // Unity reloading scripts: next time
  }, 3000);

  window.acquireVsCodeApi = () => ({
    getState: () => JSON.parse(localStorage.getItem(key + 'state') || 'null'),
    setState: s => localStorage.setItem(key + 'state', JSON.stringify(s)),
    postMessage: msg => {
      if (msg.type === 'load') load(msg.days, false, false);
      else if (msg.type === 'fetch') load(msg.days, true, false);
      else if (msg.type === 'hidden') localStorage.setItem(key + 'hidden', JSON.stringify(msg.names || []));
      else if (msg.type === 'action') toPage({ type: 'error', message: 'This window only shows the graph: do this from VS Code or Rider.' });
    }
  });
})();
