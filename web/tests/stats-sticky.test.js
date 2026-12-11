'use strict';
const fs = require('node:fs');
const path = require('node:path');
const { test } = require('node:test');
const assert = require('node:assert/strict');
const { loadPage } = require('./page.js');

const WEB = path.join(__dirname, '..');
const css = fs.readFileSync(path.join(WEB, 'style.css'), 'utf8');
const html = fs.readFileSync(path.join(WEB, 'index.html'), 'utf8');

const SEASON = { id: 1, name: 'ZST 4', current: true };
const ROW = {
  pokemon: 'Pikachu', dex: 1, sprite: 'pikachu', tier: 'A', tera: null, teamId: 1, mine: false,
  trainer: 'alice', team: 'Team alice', seasonId: SEASON.id, season: SEASON.name, gp: 1,
};
const ALL = 'all';
const PHONE = 620;
const HEADER_HEIGHT = 97;
const WINDOW_WIDTH = 1385;
const STATS_TAB = 'body:has(#app:not([hidden]) #view-stats:not([hidden]))';
const PINNED = ['header', '.stats-head'];
const STATS_ANCESTORS = ['html', 'body', 'main', '#app', '#view-stats', '.stats-view', '#stats-body'];
const SCROLLING = /overflow(-x|-y)?\s*:\s*(auto|scroll|hidden|clip)/;

const settled = () => new Promise((resolve) => setImmediate(resolve));

function rules(source) {
  const found = [];
  const pattern = /([^{}]+)\{([^{}]*)\}/g;
  for (let match = pattern.exec(source); match; match = pattern.exec(source))
    found.push({ selectors: match[1].trim().split(',').map((selector) => selector.trim()), body: match[2] });
  return found;
}

function mediaBlocks(width) {
  const opener = `@media (max-width: ${width}px) {`;
  const blocks = [];
  for (let start = css.indexOf(opener); start >= 0; start = css.indexOf(opener, start + 1)) {
    let depth = 0;
    for (let i = css.indexOf('{', start); i < css.length; i++) {
      if (css[i] === '{')
        depth++;
      else if (css[i] === '}' && --depth === 0) {
        blocks.push(css.slice(css.indexOf('{', start) + 1, i));
        break;
      }
    }
  }
  return blocks.join('\n');
}

function layer(name) {
  const value = css.match(new RegExp(`--layer-${name}: (\\d+);`));
  assert.ok(value, `--layer-${name} is defined`);
  return Number(value[1]);
}

async function statsPage(season) {
  const page = loadPage();
  page.evaluate('Auth').authFetch = async (url) => ({
    ok: true, status: 200,
    json: async () => (url.startsWith('/api/seasons') ? [SEASON] : [ROW]),
  });
  await page.evaluate('ensureStats()');
  const control = page.document.getElementById('stats-filter-season');
  control.value = season;
  page.fire(control, 'change');
  await settled();
  return page;
}

test('every Stats table renders straight into the page with no scrolling wrapper', async () => {
  for (const season of [String(SEASON.id), ALL]) {
    const page = await statsPage(season);
    const body = page.document.getElementById('stats-body');
    const [table] = body.children.filter((child) => child.tagName === 'TABLE');
    assert.ok(table, `${season} renders a table`);
    assert.match(table.className, /\bstats-table\b/);
    assert.equal(table.parentNode, body);
  }
});

test('nothing between the window and the Stats table scrolls or unsticks its header', () => {
  for (const { selectors, body } of rules(css)) {
    const ancestor = selectors.some((selector) =>
      STATS_ANCESTORS.some((name) => selector === name || selector.endsWith(` ${name}`)));
    if (!ancestor || !SCROLLING.test(body))
      continue;
    assert.deepEqual(selectors, ['html'], `${selectors.join(', ')} scrolls: ${body.trim()}`);
  }
  assert.match(css, /^html:has\(#app:not\(\[hidden\]\) #view-stats:not\(\[hidden\]\)\) \{ overflow-x: visible; \}/m);
});

test('the Stats header sticks under a named offset with an opaque background', () => {
  const th = rules(css).find(({ selectors, body }) =>
    selectors.includes('.stats-table th') && body.includes('position: sticky'));
  assert.ok(th, 'a sticky .stats-table th rule');
  assert.match(th.body, /top: var\(--stuck-top\);/);
  assert.match(th.body, /background: var\(--card\);/);
  assert.match(css, /^:root \{ --stuck-top: 0px; \}/m);
});

test('pinned cells sit under the header, the corner over both and a dragged column over all', () => {
  assert.ok(layer('pinned') < layer('stuck'));
  assert.ok(layer('stuck') < layer('corner'));
  assert.ok(layer('corner') < layer('dragging'));
  const literal = rules(css).filter(({ selectors, body }) =>
    selectors.some((selector) => selector.includes('stats-')) && /z-index: \d/.test(body));
  assert.deepEqual(literal.map(({ selectors }) => selectors.join(', ')), []);
});

test('on a phone the site header stays put on the Stats tab and the table header sticks beneath it', () => {
  const phone = mediaBlocks(PHONE);
  const stats = 'body:has\\(#app:not\\(\\[hidden\\]\\) #view-stats:not\\(\\[hidden\\]\\)\\)';
  assert.match(phone, /:root \{ --stuck-top: var\(--header-h, 56px\); \}/);
  assert.match(phone, new RegExp(`${stats} header \\{ position: fixed; top: 0; left: 0; right: 0; \\}`));
  assert.match(phone, new RegExp(`${stats} main \\{ padding-top: calc\\(var\\(--header-h, 56px\\) \\+ var\\(--main-pad\\)\\); \\}`));
});

test('a page wider than a phone never zooms out to fit the Stats table', () => {
  const viewport = html.match(/<meta name="viewport" content="([^"]*)">/);
  assert.ok(viewport);
  assert.match(viewport[1], /\bminimum-scale=1\.0\b/);
});

test('the header height offset follows the header whenever it resizes', () => {
  const observed = [];
  class ResizeObserver {
    constructor(callback) {
      this.callback = callback;
    }

    observe(target) {
      observed.push({ target, callback: this.callback });
    }
  }
  const page = loadPage({ globals: { ResizeObserver } });
  const header = page.document.querySelector('header');
  const watch = observed.find(({ target }) => target === header);
  assert.ok(watch, 'the header is observed');
  header.offsetHeight = HEADER_HEIGHT;
  watch.callback();
  assert.equal(page.document.documentElement.style['--header-h'], `${HEADER_HEIGHT}px`);
});

test('scrolling the Stats table sideways leaves the site header and the Stats filters on screen', () => {
  const statsRules = rules(css).filter(({ selectors }) => selectors.some((selector) => selector.startsWith(STATS_TAB)));
  const body = statsRules.find(({ selectors }) => selectors.includes(STATS_TAB));
  assert.ok(body, 'a Stats tab rule for body itself');
  assert.match(body.body, /width: max-content;/, 'body spans the table so pinned blocks can slide with the scroll');
  assert.match(body.body, /min-width: 100%;/);
  for (const name of PINNED) {
    const pinned = statsRules.find(({ selectors, body: rule }) =>
      selectors.some((selector) => selector.endsWith(` ${name}`)) && rule.includes('position: sticky'));
    assert.ok(pinned, `${name} is pinned on the Stats tab`);
    assert.match(pinned.body, /left: (0|var\(--main-pad\));/, `${name} holds the left edge`);
    assert.match(pinned.body, /width: [^;]*var\(--window-w/, `${name} stays one window wide`);
    assert.doesNotMatch(pinned.body, /\btop:/, `${name} still scrolls away vertically on a desktop`);
  }
  assert.match(css, /^main \{[^}]*padding: var\(--main-pad\);/m, 'the filters pin at the gutter main pads with');
});

test('the window width offset follows the window whenever it resizes', () => {
  const observed = [];
  class ResizeObserver {
    constructor(callback) {
      this.callback = callback;
    }

    observe(target) {
      observed.push({ target, callback: this.callback });
    }
  }
  const page = loadPage({ globals: { ResizeObserver } });
  const root = page.document.documentElement;
  const watch = observed.find(({ target }) => target === root);
  assert.ok(watch, 'the root element is observed');
  root.clientWidth = WINDOW_WIDTH;
  watch.callback();
  assert.equal(root.style['--window-w'], `${WINDOW_WIDTH}px`);
});
