// Where the .NET API lives. Netlify serves this folder as static files and has
// no build step, so this is plain runtime config, edit it, commit, redeploy.
//
// The API cannot be hosted on Netlify (no .NET runtime, and the draft clock and
// SignalR hub both need a long-lived process). Point this at wherever the
// server is deployed, Azure App Service, Fly.io, Render, a VPS. See DEPLOY.md.
//
// Whatever origin serves this page must also appear in the server's
// Cors:Origins config, or the browser will block every request.
window.DRAFT_CONFIG = {
  // Locally and at loomhozer.ca the same .NET server serves this page AND the
  // API, so calls are same-origin (relative "/api/..."). No CORS, and an isolated
  // instance on another port talks to itself rather than to :5211.
  apiBase:
    location.hostname === 'localhost' || location.hostname === '127.0.0.1' || location.hostname.endsWith('loomhozer.ca')
      ? ''
      // Legacy: the Netlify deploy reaches the local API via ngrok.
      : 'https://diagram-thread-perplexed.ngrok-free.dev',

  // Our self-hosted Showdown server, as host:port. The Teambuilder tab opens the
  // official Showdown client pointed at it (play.pokemonshowdown.com/~~<server>),
  // which is how you reach a custom server without hosting the client too.
  showdownServer:
    location.hostname === 'localhost' || location.hostname === '127.0.0.1'
      ? 'localhost:8787'
      // Self-hosted Showdown server, tunnelled at its own subdomain (the ~~
      // client syntax needs a host, not a path, so a subdomain, not /showdown).
      : location.hostname.endsWith('loomhozer.ca')
        ? 'showdown.loomhozer.ca'
        : 'REPLACE-ME.example.com:8787',

  // Past seasons' sites, frozen on their own branch and server, by the URL
  // fragment that opens them in place: zst.loomhozer.ca#ZST 4 Archive.
  archives: {
    'ZST 4 Archive': location.hostname.endsWith('loomhozer.ca') ? 'https://zst4.loomhozer.ca' : 'http://localhost:5212',
  },
};

// There is deliberately no teamId or userId here. Identity comes from the
// signed-in Discord session; a value in this file would be a suggestion any
// visitor could edit.
