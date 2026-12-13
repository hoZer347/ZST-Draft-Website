const TEAM_BANNER_TITLE_MAX = 60;
const TEAM_BANNER_ACCEPT = 'image/png,image/jpeg,image/webp';

function iconButton(className, glyph, label) {
  const b = document.createElement('button');
  b.type = 'button';
  b.className = className;
  b.textContent = glyph;
  b.setAttribute('aria-label', label);
  b.title = label;
  return b;
}

function renderTeamBanner(box, data, { canEdit, season, onChange, footer }) {
  const banner = data.banner ?? { title: null, imageUrl: null };
  const base = `/api/players/${encodeURIComponent(data.discordId)}/banner`;
  const rerender = () => renderTeamBanner(box, data, { canEdit, season, onChange, footer });

  const send = async (path, init) => {
    try {
      const res = await Auth.authFetch(base + path, init);
      if (!res.ok) {
        const body = await res.json().catch(() => null);
        throw new Error(body?.error ?? `Failed (${res.status})`);
      }
      data.banner = await res.json();
      rerender();
      onChange?.(data.banner);
    } catch (e) {
      let err = box.querySelector('.team-banner-error');
      if (!err) {
        err = document.createElement('p');
        err.className = 'team-banner-error';
        box.append(err);
      }
      err.textContent = e.message;
    }
  };

  const media = document.createElement('div');
  media.className = 'team-banner-media';
  if (banner.imageUrl) {
    const backdrop = document.createElement('img');
    backdrop.className = 'team-banner-backdrop';
    backdrop.alt = '';
    backdrop.src = banner.imageUrl;
    const img = document.createElement('img');
    img.className = 'team-banner-img';
    img.alt = '';
    img.src = banner.imageUrl;
    media.append(backdrop, img);
  } else {
    const holder = document.createElement('div');
    holder.className = 'team-banner-default';
    holder.append(avatarBubble(data.avatarUrl, 'team-banner-avatar'));
    media.append(holder);
  }

  const text = document.createElement('div');
  text.className = 'team-banner-text';
  const row = document.createElement('div');
  row.className = 'team-banner-titlerow';
  const custom = banner.title != null;
  const title = document.createElement('div');
  title.className = 'team-banner-title';
  title.textContent = banner.title ?? data.username;
  if (!custom) linkCoach(title, data.discordId, season);
  row.append(title);
  text.append(row);
  if (custom) {
    const coach = document.createElement('div');
    coach.className = 'team-banner-coach';
    coach.textContent = data.username;
    text.append(linkCoach(coach, data.discordId, season));
  }
  if (footer) text.append(footer);

  if (canEdit) {
    const tools = document.createElement('div');
    tools.className = 'team-banner-tools';
    const file = document.createElement('input');
    file.type = 'file';
    file.accept = TEAM_BANNER_ACCEPT;
    file.hidden = true;
    file.onchange = () => {
      const picked = file.files?.[0];
      file.value = '';
      if (picked) send('/image', { method: 'PUT', body: picked });
    };
    const upload = iconButton('team-banner-upload', '\u2B06', 'Upload image');
    upload.onclick = () => file.click();
    tools.append(upload, file);
    if (banner.imageUrl) {
      const remove = iconButton('team-banner-remove', '\u2715', 'Remove image');
      remove.onclick = () => send('/image', { method: 'DELETE' });
      tools.append(remove);
    }
    media.append(tools);

    const edit = iconButton('team-banner-edit-title', '\u270E', 'Edit title');
    edit.onclick = () => {
      const input = document.createElement('input');
      input.className = 'team-banner-title-input';
      input.maxLength = TEAM_BANNER_TITLE_MAX;
      input.value = banner.title ?? '';
      input.setAttribute('aria-label', 'Title');
      let done = false;
      const finish = (save) => {
        if (done) return;
        done = true;
        if (save) send('/title', {
          method: 'PUT',
          headers: { 'Content-Type': 'application/json' },
          body: JSON.stringify({ title: input.value }),
        });
        else rerender();
      };
      input.onkeydown = (e) => {
        if (e.key === 'Enter') { e.preventDefault(); finish(true); }
        else if (e.key === 'Escape') { e.preventDefault(); finish(false); }
      };
      input.onblur = () => finish(true);
      row.replaceChildren(input);
      input.focus();
    };
    row.append(edit);
  }

  box.replaceChildren(media, text);
  box.hidden = false;
}
