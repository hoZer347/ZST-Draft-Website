'use strict';

// Small client for the demo site: a dev token per coach (cached), sent as a Bearer.

const UNAUTHORISED = 401;
const NETWORK_ATTEMPTS = 4;
const NETWORK_RETRY_MS = 1000;

function pause(ms) {
  return new Promise((resolve) => setTimeout(resolve, ms));
}

function createApi({ baseUrl, fetchFn = fetch, sleep = pause }) {
  const tokens = new Map();

  async function mint(account) {
    const query = new URLSearchParams();
    if (account.name) query.set('name', account.name);
    if (account.admin) query.set('admin', 'true');
    if (account.avatarUrl) query.set('avatar', account.avatarUrl);
    const url = `${baseUrl}/dev/token/${encodeURIComponent(account.id)}?${query}`;
    const response = await fetchFn(url, { method: 'POST' });
    if (!response.ok) throw new Error(`token for ${account.id} failed with ${response.status}`);
    const body = await response.json();
    tokens.set(account.id, body.accessToken);
    return body;
  }

  async function send(account, method, path, body) {
    let failure = null;
    for (let attempt = 0; attempt < NETWORK_ATTEMPTS; attempt++) {
      try {
        return await fetchFn(`${baseUrl}${path}`, {
          method,
          headers: {
            Authorization: `Bearer ${tokens.get(account.id)}`,
            'Content-Type': 'application/json',
          },
          body: body === undefined ? undefined : JSON.stringify(body),
        });
      } catch (error) {
        failure = error;
        await sleep(NETWORK_RETRY_MS);
      }
    }
    throw new Error(`${method} ${path} could not connect: ${failure.message}`);
  }

  async function call(account, method, path, body) {
    for (let attempt = 0; attempt < 2; attempt++) {
      if (!tokens.has(account.id)) await mint(account);
      const response = await send(account, method, path, body);
      if (response.status === UNAUTHORISED) {
        tokens.delete(account.id);
        continue;
      }
      const text = await response.text();
      if (!response.ok) throw new Error(`${method} ${path} failed with ${response.status} ${text}`.trim());
      return text === '' ? null : JSON.parse(text);
    }
    throw new Error(`${method} ${path} stayed unauthorised`);
  }

  async function getPublic(path) {
    const response = await fetchFn(`${baseUrl}${path}`);
    if (!response.ok) throw new Error(`GET ${path} failed with ${response.status}`);
    return response.json();
  }

  return { mint, call, getPublic };
}

module.exports = { createApi };
