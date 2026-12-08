'use strict';

// Prints the league format's move / item catalogue as JSON, for the site's bans tab.

const { buildCatalog } = require('../lib/league-bans');
const { ZST_SEASON_4_NAME } = require('../showdown-config/custom-formats');

try {
  process.stdout.write(JSON.stringify(buildCatalog(ZST_SEASON_4_NAME)));
} catch (e) {
  process.stderr.write(`ban-catalog: ${e && e.stack || e}\n`);
  process.exit(1);
}
