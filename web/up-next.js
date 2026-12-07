// The Draft tab's "Up next" strip: the coaches due after the ones on the clock, in
// pick order, from the server's upNext. Hidden when no turn is coming.
function renderUpNext(box, s, myTeamId, season) {
  const upNext = s.state === 'Running' && s.current ? s.upNext ?? [] : [];
  box.hidden = upNext.length === 0;
  box.querySelector('.up-next-list').replaceChildren(...upNext.map((teamId) =>
    upNextEntry(s.teams.find((t) => t.id === teamId), teamId === myTeamId, season)));
}

function upNextEntry(team, mine, season) {
  const li = document.createElement('li');
  li.className = `up-next-entry${mine ? ' up-next-entry--mine' : ''}`;
  const name = Object.assign(document.createElement('span'), { className: 'up-next-name', textContent: team.coachName });
  li.append(avatarBubble(team.avatarUrl, 'up-next-avatar'), linkCoach(name, team.coachId, season));
  return li;
}
