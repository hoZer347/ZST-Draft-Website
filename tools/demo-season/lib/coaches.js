'use strict';

// Who the eight coaches are: the user plus the seven best DraftBot trainers.

const BOT_ID_PREFIX = 'demo-net-';
const BOT_NAME_PREFIX = 'DraftNet ';
const BOT_ID_PATTERN = /^demo-net-(\d+)$/;

function botAccount(trainer) {
  return { id: `${BOT_ID_PREFIX}${trainer}`, name: `${BOT_NAME_PREFIX}${trainer}`, admin: false, trainer };
}

function userAccount(user) {
  return { id: user.DiscordId, name: user.Name, avatarUrl: user.AvatarUrl, admin: true, trainer: null };
}

function trainerOfCoach(coachId) {
  const match = BOT_ID_PATTERN.exec(coachId ?? '');
  return match === null ? null : Number(match[1]);
}

function botAccounts(manifest, coachCount) {
  const wanted = coachCount - 1;
  if (manifest.Bots.length < wanted) {
    throw new Error(`the snapshot has ${manifest.Bots.length} bot trainers, ${wanted} needed`);
  }
  return manifest.Bots.slice(0, wanted).map(botAccount);
}

module.exports = { botAccount, userAccount, trainerOfCoach, botAccounts, BOT_ID_PREFIX };
