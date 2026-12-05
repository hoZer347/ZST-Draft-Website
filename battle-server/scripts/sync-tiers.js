'use strict';

// Regenerate data/tiers.json from the league's Google Sheet now (lib/tier-sync.js).
// serve-client.js already does this on start and every 30 minutes, re-patching the
// client when the tiers change; this is the one-off for a machine not running it.
//
//   node scripts/sync-tiers.js
// Then re-run patch-client-tiers.js.

const { syncTiers, TIERS_FILE } = require('../lib/tier-sync');

syncTiers()
  .then(({ changed, count, counts }) => console.log(changed ? 'wrote' : 'unchanged', TIERS_FILE, '-', count, 'mons', JSON.stringify(counts)))
  .catch((e) => { console.error('sync-tiers failed:', e.message); process.exit(1); });
