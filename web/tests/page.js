'use strict';
// Loads index.html and the scripts it lists into a vm context over a stand-in DOM, so a
// test can drive a tab as a browser would. Whatever the stand-in does not model reads as
// an inert placeholder that absorbs any use; selectors are a tag, #id, .class or [attr="value"].
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const WEB_ROOT = path.join(__dirname, '..');
const PAGE = 'index.html';
const SERVED_SCRIPTS = new Set(['runtime-config.js']);
const ORIGIN = 'http://localhost';
const TEXT = '#text';
const FRAGMENT = '#document-fragment';
const VOID_TAGS = new Set(['br', 'hr', 'img', 'input', 'link', 'meta', 'source']);
const FLAGS = new Set(['hidden', 'checked', 'disabled']);
const TOKEN = /<!--[\s\S]*?-->|<![^>]*>|<\/([\w-]+)\s*>|<([\w-]+)((?:\s+[^\s=>/]+(?:\s*=\s*(?:"[^"]*"|'[^']*'|[^\s>]+))?)*)\s*\/?>|([^<]+)/g;
const ATTRIBUTE = /([^\s=>/]+)(?:\s*=\s*(?:"([^"]*)"|'([^']*)'|([^\s>]+)))?/g;
const COMPOUND = /^([a-z][\w-]*)?((?:[#.][\w-]+|\[[\w-]+(?:="[^"]*")?\])*)$/i;
const PART = /[#.][\w-]+|\[([\w-]+)(?:="([^"]*)")?\]/g;

// ── stand-in DOM ─────────────────────────────────────────────────────────

const NOT_A_PROMISE = 'then';

const INERT = new Proxy(function () {}, {
  get: (_, prop) => (prop === Symbol.toPrimitive ? () => ''
    : prop === Symbol.iterator ? function* () {}
    : prop === NOT_A_PROMISE ? undefined
    : INERT),
  set: () => true,
  apply: () => INERT,
  construct: () => INERT,
});

const LENIENT = {
  get: (target, prop, receiver) =>
    (typeof prop === 'symbol' || prop === NOT_A_PROMISE || prop in target
      ? Reflect.get(target, prop, receiver)
      : INERT),
};

class Element {
  constructor(tag) {
    Object.assign(this, {
      tagName: tag.toUpperCase(), id: '', className: '', value: '', text: '',
      hidden: false, checked: false, disabled: false,
      dataset: {}, attributes: {}, children: [], listeners: {}, parentNode: null,
      style: new Proxy({ setProperty(name, value) { this[name] = value; } }, LENIENT),
    });
  }

  get classList() {
    const names = () => this.className.split(/\s+/).filter(Boolean);
    const write = (list) => { this.className = list.join(' '); };
    const contains = (name) => names().includes(name);
    const add = (...added) => write([...new Set([...names(), ...added])]);
    const remove = (...removed) => write(names().filter((name) => !removed.includes(name)));
    const toggle = (name, force = !contains(name)) => { (force ? add : remove)(name); return force; };
    return { contains, add, remove, toggle };
  }

  get textContent() {
    return this.children.length ? this.children.map((child) => child.textContent).join('') : this.text;
  }

  set textContent(value) {
    this.replaceChildren();
    this.text = String(value);
  }

  set innerHTML(_) {
    this.replaceChildren();
  }

  setAttribute(name, value) {
    this.attributes[name] = String(value);
    if (FLAGS.has(name)) this[name] = true;
    else if (name === 'class') this.className = String(value);
    else if (name === 'id' || name === 'value') this[name] = String(value);
    else if (name.startsWith('data-'))
      this.dataset[name.slice('data-'.length).replace(/-(\w)/g, (_, letter) => letter.toUpperCase())] = String(value);
  }

  getAttribute(name) {
    return name.startsWith('data-')
      ? this.dataset[name.slice('data-'.length).replace(/-(\w)/g, (_, letter) => letter.toUpperCase())] ?? null
      : this.attributes[name] ?? null;
  }

  hasAttribute(name) {
    return this.getAttribute(name) !== null;
  }

  removeAttribute(name) {
    delete this.attributes[name];
    if (FLAGS.has(name)) this[name] = false;
  }

  get childNodes() {
    return this.children;
  }

  appendChild(node) {
    if (node.tagName === FRAGMENT.toUpperCase()) {
      for (const child of [...node.children]) this.appendChild(child);
      return node;
    }
    node.remove();
    node.parentNode = this;
    this.children.push(node);
    return node;
  }

  append(...nodes) {
    for (const node of nodes)
      this.appendChild(node instanceof Element ? node : Object.assign(element(TEXT), { text: String(node) }));
  }

  replaceChildren(...nodes) {
    for (const child of this.children) child.parentNode = null;
    this.children = [];
    this.text = '';
    this.append(...nodes);
  }

  insertSiblings(offset, nodes) {
    const parent = this.parentNode;
    const wrapped = nodes.map((node) => (node instanceof Element ? node : Object.assign(element(TEXT), { text: String(node) })));
    for (const node of wrapped) node.remove();
    const at = parent.children.indexOf(this) + offset;
    for (const node of wrapped) node.parentNode = parent;
    parent.children.splice(at, 0, ...wrapped);
  }

  after(...nodes) {
    this.insertSiblings(1, nodes);
  }

  replaceWith(...nodes) {
    const parent = this.parentNode;
    if (!parent) return;
    this.insertSiblings(0, nodes.filter((node) => node !== this));
    if (!nodes.includes(this)) this.remove();
  }

  remove() {
    if (!this.parentNode) return;
    this.parentNode.children = this.parentNode.children.filter((child) => child !== this);
    this.parentNode = null;
  }

  scrollIntoView(options) {
    this.scrolledIntoView = options;
  }

  addEventListener(type, listener) {
    (this.listeners[type] ??= []).push(listener);
  }

  matches(selector) {
    const match = COMPOUND.exec(selector.trim());
    if (!match) return false;
    const [, tag, rest] = match;
    return (!tag || tag.toUpperCase() === this.tagName)
      && [...rest.matchAll(PART)].every(([part, name, value]) => (
        name ? this.hasAttribute(name) && (value === undefined || this.getAttribute(name) === value)
          : part[0] === '#' ? this.id === part.slice(1)
          : this.classList.contains(part.slice(1))));
  }

  closest(selector) {
    for (let node = this; node; node = node.parentNode)
      if (node.matches(selector)) return node;
    return null;
  }

  descendants() {
    return this.children.flatMap((child) => [child, ...child.descendants()]);
  }

  querySelectorAll(selector) {
    return this.descendants().filter((node) => node.matches(selector));
  }

  querySelector(selector) {
    return this.querySelectorAll(selector)[0] ?? null;
  }
}

// A <dialog>: open while shown, and like a browser it fires close a task after close().
class Dialog extends Element {
  constructor(tag) {
    super(tag);
    this.open = false;
  }

  showModal() {
    this.open = true;
  }

  close() {
    if (!this.open) return;
    this.open = false;
    setImmediate(() => fire(this, 'close'));
  }
}

function element(tag) {
  return new Proxy(tag.toLowerCase() === 'dialog' ? new Dialog(tag) : new Element(tag), LENIENT);
}

// ── markup ───────────────────────────────────────────────────────────────

function read(file) {
  return fs.readFileSync(path.join(WEB_ROOT, file), 'utf8');
}

function parse(html) {
  const root = element('#document');
  let open = root;
  for (const [, closing, tag, attributes, text] of html.matchAll(TOKEN)) {
    if (closing) {
      const closed = open.closest(closing);
      if (closed) open = closed.parentNode;
    } else if (tag) {
      const node = open.appendChild(element(tag));
      for (const [, name, double, single, bare] of attributes.matchAll(ATTRIBUTE))
        node.setAttribute(name, double ?? single ?? bare ?? '');
      if (!VOID_TAGS.has(tag.toLowerCase())) open = node;
    } else if (text?.trim()) {
      open.append(text);
    }
  }
  for (const select of root.querySelectorAll('select'))
    select.value = select.querySelector('option')?.value ?? '';
  return root;
}

// ── page ─────────────────────────────────────────────────────────────────

function storage() {
  const items = new Map();
  return {
    getItem: (key) => items.get(key) ?? null,
    setItem: (key, value) => { items.set(key, String(value)); },
    removeItem: (key) => { items.delete(key); },
  };
}

function option(label, value) {
  return Object.assign(element('option'), { text: String(label), value: String(value) });
}

function fire(node, type, init = {}) {
  const event = { type, target: node, currentTarget: node, preventDefault() {}, stopPropagation() {}, ...init };
  if (Object.hasOwn(node, `on${type}`)) node[`on${type}`](event);
  for (const listener of node.listeners[type] ?? []) listener(event);
}

// The session history of one tab: push and replace move the address like a browser's,
// and back, forward and go step through the entries and fire popstate on the window,
// then hashchange when the fragment changed. navigate is a fragment typed into the
// address bar: a new entry with no state, announced the same way.
function browserHistory(location, dispatch) {
  const entries = [{ state: null, url: location.href }];
  let index = 0;
  const visit = (url) => {
    const next = new URL(url, location.href);
    Object.assign(location, { href: next.href, pathname: next.pathname, search: next.search, hash: next.hash });
  };
  const announce = (state, hashBefore) => {
    dispatch('popstate', { state });
    if (location.hash !== hashBefore) dispatch('hashchange', {});
  };
  const go = (delta = 0) => {
    const target = index + delta;
    if (delta === 0 || target < 0 || target >= entries.length) return;
    const hashBefore = location.hash;
    index = target;
    visit(entries[index].url);
    announce(entries[index].state, hashBefore);
  };
  const navigate = (url) => {
    const hashBefore = location.hash;
    visit(url);
    entries.splice(index + 1, Infinity, { state: null, url: location.href });
    index++;
    announce(null, hashBefore);
  };
  return {
    get state() { return entries[index].state; },
    get length() { return entries.length; },
    get index() { return index; },
    entries: () => entries.map((entry) => entry.url),
    pushState(state, _, url = location.href) {
      visit(url);
      entries.splice(index + 1, Infinity, { state: structuredClone(state), url: location.href });
      index++;
    },
    replaceState(state, _, url = location.href) {
      visit(url);
      entries[index] = { state: structuredClone(state), url: location.href };
    },
    go,
    navigate,
    back: () => go(-1),
    forward: () => go(1),
  };
}

function loadPage({ url = `${ORIGIN}/`, globals = {} } = {}) {
  const root = parse(read(PAGE));
  const document = new Proxy({
    documentElement: root.querySelector('html'),
    head: root.querySelector('head'),
    body: root.querySelector('body'),
    title: '',
    createElement: element,
    createDocumentFragment: () => element(FRAGMENT),
    getElementById: (id) => root.descendants().find((node) => node.id === id) ?? null,
    querySelector: (selector) => root.querySelector(selector),
    querySelectorAll: (selector) => root.querySelectorAll(selector),
    addEventListener() {},
  }, LENIENT);
  const address = new URL(url);
  const location = {
    href: address.href, origin: ORIGIN, hostname: 'localhost',
    pathname: address.pathname, search: address.search, hash: address.hash,
    reload() {}, replace() {}, assign() {},
  };
  const windowListeners = {};
  const dispatch = (type, init) => {
    for (const listener of windowListeners[type] ?? []) listener({ type, ...init });
  };
  const history = browserHistory(location, dispatch);
  const context = vm.createContext({
    document, console, URL, URLSearchParams, location, history,
    localStorage: storage(), sessionStorage: storage(),
    navigator: INERT, signalR: INERT,
    fetch: () => new Promise(() => {}),
    setTimeout: () => 0, clearTimeout() {}, setInterval: () => 0, clearInterval() {},
    requestAnimationFrame: () => 0,
    addEventListener: (type, listener) => { (windowListeners[type] ??= []).push(listener); },
    removeEventListener() {},
    matchMedia: () => ({ matches: false, addEventListener() {} }),
    Option: option,
    ...globals,
  });
  vm.runInContext('globalThis.window = globalThis.self = globalThis;', context);
  const local = root.querySelectorAll('script')
    .map((script) => script.getAttribute('src'))
    .filter((src) => src && !/^[a-z]+:/i.test(src))
    .map((src) => src.split('?')[0])
    .filter((src) => !SERVED_SCRIPTS.has(src));
  for (const script of local) vm.runInContext(read(script), context, { filename: script });
  return { document, history, scripts: local, evaluate: (code) => vm.runInContext(code, context), fire, dispatch };
}

module.exports = { loadPage };
