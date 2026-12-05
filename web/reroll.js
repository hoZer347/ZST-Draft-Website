// The Reroll tab: the top of the standings each choose one drafted mon to replace,
// then take an offer from its tier or reject and keep their team. Choices stay
// hidden until every coach has decided, then the whole round is revealed.
//
// A plain <script> before app.js; the DOM code only runs at call time, against
// app.js globals.
(function () {
  'use strict';

  const STATE_LABEL = { NotStarted: 'Not started', Running: 'Open', Complete: 'Complete' };

  // #region State + loading

  let data = null;
  let chosenMon = null;
  let wired = false;

  async function ensureReroll() {
    if (!wired) wire();
    const league = viewLeagueId();
    if (league == null) { data = null; renderEmpty('No league yet'); return; }
    try {
      const res = await Auth.authFetch(`/api/leagues/${league}/reroll`);
      if (league !== viewLeagueId()) return; // a season change owns the tab
      if (res.status === 404) { data = null; renderEmpty('No draft yet'); return; }
      if (!res.ok) throw new Error(`Failed (${res.status})`);
      const loaded = await res.json();
      if (league !== viewLeagueId()) return;
      data = loaded;
      if (league === leagueId) rosterKeyCache = data.rosterKey ?? null;
    } catch (e) {
      showRerollError(`Couldn't load the reroll: ${e.message}`);
      return;
    }
    renderReroll();
  }

  function wire() {
    wired = true;
    $('reroll-start').onclick = () => adminAct('start');
    $('reroll-finish').onclick = () => {
      if (confirm('Finish the reroll now? Undecided coaches are rejected.')) adminAct('finish');
    };
    $('reroll-abort').onclick = () => {
      if (confirm('Abort the reroll? Swaps are undone, but every roll is kept.')) adminAct('abort');
    };
    $('reroll-confirm').onclick = () => act('accept', { teamId: data.myTeamId, pokemonEntryId: chosenMon });
    $('reroll-reject').onclick = () => {
      if (confirm('Reject your reroll and keep your team?')) act('reject', { teamId: data.myTeamId });
    };
  }

  // #endregion

  // #region Actions

  async function act(action, body) {
    showRerollError(await postDraft(`/api/leagues/${viewLeagueId()}/reroll/${action}`, body) ?? '');
    await ensureReroll();
  }

  async function adminAct(action) {
    showRerollError(await postDraft(`/api/admin/leagues/${viewLeagueId()}/reroll/${action}`) ?? '');
    await ensureReroll();
  }

  function showRerollError(msg) {
    const p = $('reroll-error');
    p.textContent = msg;
    p.hidden = !msg;
  }

  // #endregion

  // #region Rendering

  function renderEmpty(text) {
    $('reroll-seeds').replaceChildren(muted(text));
    $('reroll-state').textContent = '–';
    $('reroll-count').textContent = '–';
    for (const id of ['reroll-start', 'reroll-finish', 'reroll-abort', 'reroll-banner', 'reroll-turn', 'reroll-results-card']) {
      $(id).hidden = true;
    }
  }

  function renderReroll() {
    const d = data;
    const mine = d.entries.find((e) => e.teamId === d.myTeamId);
    const pending = d.entries.filter((e) => !e.done).length;

    renderSeeds(d);
    $('reroll-state').textContent = STATE_LABEL[d.state];
    $('reroll-count').textContent = d.state === 'NotStarted' ? '–' : `${d.entries.length - pending} / ${d.entries.length}`;
    $('reroll-start').hidden = !(d.isAdmin && d.state === 'NotStarted' && d.draftComplete);
    $('reroll-finish').hidden = !(d.isAdmin && d.state === 'Running');
    $('reroll-abort').hidden = !(d.isAdmin && d.state !== 'NotStarted');

    const banner = $('reroll-banner');
    banner.textContent =
      d.state === 'NotStarted' && !d.draftComplete ? 'Draft not complete'
        : d.state === 'Running' && mine?.done ? `Waiting on ${pending} coach${pending === 1 ? '' : 'es'}`
          : '';
    banner.hidden = !banner.textContent;

    renderMyReroll(d, mine);
    renderResults(d);
  }

  function renderSeeds(d) {
    const list = $('reroll-seeds');
    if (!d.entries.length) { list.replaceChildren(muted('No standings yet')); return; }
    list.replaceChildren(...d.entries.map((e) => {
      const li = document.createElement('li');
      li.className = `reroll-seed${e.teamId === d.myTeamId ? ' reroll-seed--mine' : ''}`;
      const seed = document.createElement('span');
      seed.className = 'reroll-seed-num';
      seed.textContent = `#${e.seed}`;
      const coach = document.createElement('span');
      coach.textContent = e.coach;
      linkCoach(coach, e.coachId, viewSeason);
      const status = document.createElement('span');
      status.className = `reroll-chip${e.done ? ' reroll-chip--done' : ''}`;
      if (d.state !== 'NotStarted') status.textContent = e.done ? 'Done' : 'Waiting';
      li.append(seed, coach, status);
      return li;
    }));
  }

  function monCard(mon, selected, onSelect) {
    const card = document.createElement('button');
    card.className = `mon${selected ? ' selected' : ''}`;
    card.append(monImg(mon));
    const name = document.createElement('span');
    name.className = 'mon-name';
    name.textContent = mon.name;
    card.append(name);
    if (mon.teraType) card.append(teraTag(mon.teraType));
    card.onclick = onSelect;
    return card;
  }

  function tierBadge(tier) {
    const badge = document.createElement('span');
    badge.className = `tier-badge tier-badge--${tier}`;
    badge.textContent = tier;
    return badge;
  }

  // The coach's own undecided reroll: the mon to replace, then an offer from its tier.
  function renderMyReroll(d, mine) {
    const card = $('reroll-turn');
    card.hidden = !d.myRoster;
    if (!d.myRoster) return;

    const locked = mine.dropped;
    $('reroll-label').textContent = locked
      ? `Replacing ${locked.name} (${locked.tier} tier)`
      : 'Your reroll, choose a pokemon to replace';

    $('reroll-roster').replaceChildren(...d.myRoster.map((p) => {
      const c = monCard(p, p.pickId === locked?.pickId, () => {
        if (confirm(`Replace ${p.name}? You can't change this after.`)) act('offer', { teamId: d.myTeamId, dropPickId: p.pickId });
      });
      c.append(tierBadge(p.tier));
      c.disabled = locked != null;
      return c;
    }));

    if (!mine.offered.some((o) => o.pokemonEntryId === chosenMon)) chosenMon = null;
    $('reroll-options-label').hidden = !locked;
    $('reroll-options').replaceChildren(...mine.offered.map((o) =>
      monCard(o, o.pokemonEntryId === chosenMon, () => { chosenMon = o.pokemonEntryId; renderReroll(); })));

    const confirmBtn = $('reroll-confirm');
    confirmBtn.hidden = !locked;
    confirmBtn.disabled = chosenMon == null;
  }

  // Decided rerolls: the caller's own while the round runs, everyone's once complete.
  function renderResults(d) {
    const rows = d.entries.filter((e) => e.decision && e.decision !== 'Pending');
    $('reroll-results-card').hidden = !rows.length;
    $('reroll-results').replaceChildren(...rows.map((e) => resultRow(e, d.myTeamId)));
  }

  function nameSpan(text, extra) {
    const s = document.createElement('span');
    s.className = `pick-name${extra ? ` ${extra}` : ''}`;
    s.textContent = text;
    return s;
  }

  function resultRow(e, myTeamId) {
    const li = document.createElement('li');
    const taken = e.offered.find((o) => o.chosen);
    const mine = e.teamId === myTeamId ? ' tier-fill--mine' : '';
    li.className = taken ? `pick tier-fill tier--${e.tier}${mine}` : `pick pick--skip${mine}`;

    const main = document.createElement('div');
    main.className = 'pick-main';
    const num = document.createElement('span');
    num.className = 'pick-num';
    num.textContent = `#${e.seed}`;
    main.append(num);
    if (taken) {
      const arrow = document.createElement('span');
      arrow.className = 'reroll-arrow';
      arrow.textContent = '→';
      main.append(monImg(e.dropped), nameSpan(e.dropped.name, 'reroll-dropped'), arrow, monImg(taken), nameSpan(taken.name));
      if (taken.teraType) {
        const tera = document.createElement('span');
        tera.className = 'pick-tera';
        tera.append(teraIcon(taken.teraType));
        main.append(tera);
      }
    } else {
      main.append(nameSpan('Rejected', 'pick-skip-label'));
      if (e.dropped) main.append(monImg(e.dropped), nameSpan(e.dropped.name));
    }

    const passed = passedRun(JSON.stringify(e.offered.filter((o) => !o.chosen)));

    const end = document.createElement('div');
    end.className = 'pick-end';
    const who = document.createElement('span');
    who.className = 'pick-team';
    who.textContent = e.coach;
    linkCoach(who, e.coachId, viewSeason);
    end.append(who);
    if (e.tier) end.append(tierBadge(e.tier));

    li.append(main, passed, end);
    return li;
  }

  // #endregion

  globalThis.ensureReroll = ensureReroll;
})();
