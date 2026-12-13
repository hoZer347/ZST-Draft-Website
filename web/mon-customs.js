const MON_CUSTOMS_KEY = 'draft.monCustoms';
const MON_CUSTOMS_OFF = 'off';
const MON_NICKNAME_MAX = 18;

function monCustomsOn() {
  try { return localStorage.getItem(MON_CUSTOMS_KEY) !== MON_CUSTOMS_OFF; } catch { return true; }
}

function setMonCustomsOn(on) {
  try {
    if (on) localStorage.removeItem(MON_CUSTOMS_KEY);
    else localStorage.setItem(MON_CUSTOMS_KEY, MON_CUSTOMS_OFF);
  } catch { /* private mode */ }
}

function decorateMonCard(card, m, canEdit) {
  const on = monCustomsOn();
  const editable = on && canEdit && m.pickId != null;
  const nickname = on ? m.nickname : null;
  const customSprite = on ? m.customSprite : null;
  const rerender = () => card.replaceWith(monCard(m, { canEdit }));

  const send = async (path, init) => {
    try {
      const res = await Auth.authFetch(`/api/picks/${encodeURIComponent(m.pickId)}${path}`, init);
      if (!res.ok) {
        const body = await res.json().catch(() => null);
        throw new Error(body?.error ?? `Failed (${res.status})`);
      }
      const dto = await res.json();
      m.nickname = dto.nickname ?? null;
      m.customSprite = dto.spriteUrl ?? null;
      rerender();
    } catch (e) {
      let err = card.querySelector('.tm-custom-error');
      if (!err) {
        err = document.createElement('p');
        err.className = 'tm-custom-error';
        card.append(err);
      }
      err.textContent = e.message;
    }
  };

  const name = card.querySelector('.tm-name');
  const nameText = name.querySelector('.tm-name-text');
  if (nickname) nameText.textContent = nickname;
  if (nickname) {
    const species = document.createElement('span');
    species.className = 'tm-species';
    const italic = document.createElement('i');
    italic.textContent = m.name;
    species.append('(', italic, ')');
    name.after(species);
  }

  const img = card.querySelector('.tm-sprite');
  if (customSprite) {
    img.onerror = null;
    img.classList.add('tm-sprite--custom');
    img.src = customSprite;
  }

  if (!editable) return;

  const edit = iconButton('tm-edit-nickname', '\u270E', 'Edit nickname');
  edit.onclick = () => {
    const input = document.createElement('input');
    input.className = 'tm-nickname-input';
    input.maxLength = MON_NICKNAME_MAX;
    input.value = m.nickname ?? '';
    input.setAttribute('aria-label', 'Nickname');
    let done = false;
    const finish = (save) => {
      if (done) return;
      done = true;
      if (save) send('/nickname', {
        method: 'PUT',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ nickname: input.value }),
      });
      else rerender();
    };
    input.onkeydown = (e) => {
      if (e.key === 'Enter') { e.preventDefault(); finish(true); }
      else if (e.key === 'Escape') { e.preventDefault(); finish(false); }
    };
    input.onblur = () => finish(true);
    nameText.replaceWith(input);
    edit.hidden = true;
    input.focus();
  };
  nameText.after(edit);

  const tools = document.createElement('div');
  tools.className = 'tm-sprite-tools';
  const file = document.createElement('input');
  file.type = 'file';
  file.accept = TEAM_BANNER_ACCEPT;
  file.hidden = true;
  file.onchange = () => {
    const picked = file.files?.[0];
    file.value = '';
    if (picked) send('/sprite', { method: 'PUT', body: picked });
  };
  const upload = iconButton('tm-sprite-upload', '\u2B06', 'Upload sprite');
  upload.onclick = () => file.click();
  tools.append(upload, file);
  if (m.customSprite) {
    const reset = iconButton('tm-sprite-reset', '\u2715', 'Reset sprite');
    reset.onclick = () => send('/sprite', { method: 'DELETE' });
    tools.append(reset);
  }
  card.querySelector('.tm-top').append(tools);
}
