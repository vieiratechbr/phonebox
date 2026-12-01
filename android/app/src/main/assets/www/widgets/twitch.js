import { API, PANEL_HEADERS, api, h, haptic, toast } from '../main.js';
import { W } from '../registry.js';

// ---------------------------------------------------------------- Twitch: the streamer's own channel (fork feature)
// The agent signs in with Twitch (Settings on the PC), polls Helix and listens to EventSub; every Twitch widget reads the
// same snapshot from /api/twitch (one request for all of them) and acts through POST /api/twitch/{action}. Chat text and
// names are shown with textContent (h), so markup in them stays literal.

let snap = null, fetchedAt = 0, inflight = null, failed = false;

function refresh(force = false) {
  if (inflight) return inflight;
  if (!force && Date.now() - fetchedAt < 1200) return Promise.resolve();
  inflight = api('/twitch', 'GET', 4000)
    .then((r) => { snap = r; failed = false; }, () => { failed = true; })
    .finally(() => { fetchedAt = Date.now(); inflight = null; });
  return inflight;
}

async function act(action, params = {}) {
  haptic();
  const qs = new URLSearchParams(Object.entries(params).filter(([, v]) => v != null && v !== '')).toString();
  try {
    const r = await fetch(`${API}/twitch/${action}` + (qs ? '?' + qs : ''), { method: 'POST', cache: 'no-store', headers: PANEL_HEADERS });
    if (!r.ok) { toast((await r.json().catch(() => ({}))).error || 'A Twitch recusou', 'err'); return false; }
    return true;
  } catch (_) { toast('O PC não respondeu', 'err'); return false; }
  finally { setTimeout(() => refresh(true), 400); }
}

const pad = (n) => String(n).padStart(2, '0');
const clock = (ms) => {
  const s = Math.max(0, Math.floor(ms / 1000));
  return (s >= 3600 ? Math.floor(s / 3600) + ':' + pad(Math.floor(s / 60) % 60) : Math.floor(s / 60)) + ':' + pad(s % 60);
};
const ago = (ms) => {
  const s = Math.floor((Date.now() - ms) / 1000);
  return s < 60 ? 'agora' : s < 3600 ? Math.floor(s / 60) + ' min' : Math.floor(s / 3600) + ' h';
};
const num = (n) => (n == null ? '—' : Number(n).toLocaleString('pt-BR'));

/** What a Twitch widget shows before there is a channel to show: loading, off, signing in, signed out. */
function gate(box, title) {
  const t = h('div', 'w-title', title);
  if (!snap) { box.replaceChildren(t, h('div', 'empty', failed ? 'PC sem resposta' : 'Carregando…')); return true; }
  if (!snap.enabled) { box.replaceChildren(t, h('div', 'empty', 'Twitch desligada nas Configurações')); return true; }
  if (snap.device) {
    box.replaceChildren(t, h('div', 'tw-login', h('div', null, 'Entre em ', h('b', null, 'twitch.tv/activate')), h('div', 'tw-code', snap.device.code)));
    return true;
  }
  if (!snap.signedIn) { box.replaceChildren(t, h('div', 'empty', snap.error || 'Conecte a Twitch nas Configurações do PhoneBox (no PC)')); return true; }
  return false;
}

/** A small panel over the widget (menus, text entry); a tap outside it closes it. */
function overlay(box, ...kids) {
  box.querySelector('.tw-ov')?.remove();
  const card = h('div', 'tw-ov-card', ...kids);
  const ov = h('div', 'tw-ov', card);
  ov.addEventListener('click', (e) => { if (e.target === ov) ov.remove(); });
  box.append(ov);
  return ov;
}

function askText(box, label, value, done) {
  const input = h('input', 'tw-input');
  input.type = 'text'; input.value = value || ''; input.maxLength = 140;
  const ok = h('button', 'tw-btn primary', 'Salvar');
  const ov = overlay(box, h('div', 'tw-ov-title', label), input, h('div', 'tw-row', h('button', 'tw-btn', 'Cancelar'), ok));
  const send = async () => { const v = input.value.trim(); if (!v) return; ov.remove(); await done(v); };
  ok.addEventListener('click', send);
  ov.querySelector('.tw-btn:not(.primary)').addEventListener('click', () => ov.remove());
  input.addEventListener('keydown', (e) => { if (e.key === 'Enter') send(); });
  setTimeout(() => input.focus(), 50);
}

/** A button that needs a second tap within 3 s (ads, clearing the chat). */
function armed(btn, run) {
  let timer = 0;
  btn.addEventListener('click', () => {
    if (btn.classList.contains('armed')) { clearTimeout(timer); btn.classList.remove('armed'); run(); return; }
    haptic();
    btn.classList.add('armed');
    timer = setTimeout(() => btn.classList.remove('armed'), 3000);
  });
}

function widget(render) {
  return {
    needs: ['tick'],
    create(box, ctx) {
      box.classList.add('tw-host');
      let lastKey = '';
      const draw = (force) => {
        if (box.querySelector('.tw-ov')) return; // keep a menu or a text entry while it is open
        const key = render.key ? render.key(ctx) : JSON.stringify([snap, failed, Math.floor(Date.now() / 1000)]);
        if (!force && key === lastKey) return;
        lastKey = key;
        render.draw(box, ctx);
      };
      return { update: () => { draw(false); refresh().then(() => draw(false)); } };
    },
  };
}

// ---------------------------------------------------------------- status: live, viewers, uptime, title, category
W['twitch-status'] = widget({
  draw(box) {
    if (gate(box, 'Twitch')) return;
    const s = snap;
    const head = h('div', 'tw-head',
      h('span', 'tw-live' + (s.live ? ' on' : ''), s.live ? '● AO VIVO' : 'OFFLINE'),
      s.live ? h('span', 'tw-up', clock(Date.now() - s.startedAt)) : null,
      h('span', 'tw-name', s.name || ''));
    const stats = h('div', 'tw-stats',
      h('div', 'tw-stat', h('b', null, s.live ? num(s.viewers) : '—'), h('small', null, 'assistindo')),
      h('div', 'tw-stat', h('b', null, num(s.followers)), h('small', null, 'seguidores')));
    const title = h('div', 'tw-title', s.title || 'Sem título');
    const game = h('div', 'tw-game', '🎮 ' + (s.game || 'Sem categoria'));
    title.addEventListener('click', () => askText(box, 'Título da live', s.title, (v) => act('title', { text: v })));
    game.addEventListener('click', () => askText(box, 'Categoria (ex.: Grand Theft Auto VI)', s.game, (v) => act('game', { text: v })));
    const kids = [head, stats, title, game];
    if (!s.eventsub) kids.push(h('div', 'tw-warn', 'Chat e alertas reconectando…'));
    box.replaceChildren(...kids);
  },
});

// ---------------------------------------------------------------- chat with moderation
const BADGE = { broadcaster: '🎥', moderator: '🛡️', vip: '💎', subscriber: '⭐', founder: '⭐' };

W['twitch-chat'] = {
  needs: ['tick'],
  create(box, { o }) {
    box.classList.add('tw-host');
    let lastKey = '', list = null, stick = true;
    const menu = (m) => {
      const b = (label, run, cls = '') => { const e = h('button', 'tw-btn ' + cls, label); e.addEventListener('click', () => { ov.remove(); run(); }); return e; };
      const ov = overlay(box,
        h('div', 'tw-ov-title', h('b', null, m.name), ': ', m.text),
        h('div', 'tw-grid',
          b('🗑️ Apagar', () => act('delete', { id: m.id })),
          b('⏱️ 1 min', () => act('timeout', { user: m.userId, seconds: 60 })),
          b('⏱️ 10 min', () => act('timeout', { user: m.userId, seconds: 600 })),
          b('⛔ Banir', () => act('ban', { user: m.userId }), 'danger'),
          b('📣 Shoutout', () => act('shoutout', { user: m.userId })),
          b('Cancelar', () => {})));
      haptic();
      return ov;
    };
    const draw = () => {
      if (box.querySelector('.tw-ov')) return;
      if (!snap || !snap.enabled || snap.device || !snap.signedIn) { lastKey = ''; list = null; gate(box, 'Chat'); return; }
      const chat = snap.chat || [];
      const key = chat.length + ':' + (chat[chat.length - 1]?.id || '') + ':' + (chat[0]?.id || '');
      if (key === lastKey && list) return;
      lastKey = key;
      if (!list) {
        list = h('div', 'tw-chat');
        list.addEventListener('scroll', () => { stick = list.scrollTop + list.clientHeight >= list.scrollHeight - 30; });
        const kids = [h('div', 'w-title', 'Chat'), list];
        if (o.send !== false) {
          const input = h('input', 'tw-input tw-say');
          input.type = 'text'; input.placeholder = 'Mensagem no chat…'; input.maxLength = 500;
          const go = h('button', 'tw-btn primary', 'Enviar');
          const send = async () => { const v = input.value.trim(); if (!v) return; input.value = ''; await act('say', { text: v }); };
          go.addEventListener('click', send);
          input.addEventListener('keydown', (e) => { if (e.key === 'Enter') send(); });
          kids.push(h('div', 'tw-row tw-sayrow', input, go));
        }
        box.replaceChildren(...kids);
      }
      list.replaceChildren(...(chat.length ? chat.map((m) => {
        const name = h('b', 'tw-who', m.name);
        if (m.color) name.style.color = m.color;
        const line = h('div', 'tw-msg', (m.badges || []).map((b) => BADGE[b] || null).filter(Boolean).join(''), name, ' ', h('span', 'tw-text', m.text));
        line.dir = 'auto';
        line.addEventListener('click', () => menu(m));
        return line;
      }) : [h('div', 'empty', snap.eventsub ? 'Nenhuma mensagem ainda' : 'Conectando ao chat…')]));
      if (stick) list.scrollTop = list.scrollHeight;
    };
    return { update: () => { draw(); refresh().then(draw); } };
  },
};

// ---------------------------------------------------------------- chat modes and clearing
const MODES = [
  ['slow', '🐢 Modo lento', (m) => m.slow, (m) => (m.slow ? m.slowWait + ' s' : '')],
  ['emote', '😀 Só emotes', (m) => m.emote],
  ['followers', '❤️ Só seguidores', (m) => m.followers],
  ['subscribers', '⭐ Só inscritos', (m) => m.subscribers],
  ['unique', '🔁 Chat único', (m) => m.unique],
];

W['twitch-mod'] = widget({
  draw(box) {
    if (gate(box, 'Moderação')) return;
    const m = snap.modes || {};
    const rows = MODES.map(([mode, label, on, extra]) => {
      const active = !!(snap.modes && on(m));
      const b = h('button', 'tw-toggle' + (active ? ' on' : ''), h('span', null, label), h('small', null, active ? (extra?.(m) || 'ligado') : 'desligado'));
      b.addEventListener('click', () => act('mode', { mode, on: active ? 0 : 1 }));
      return b;
    });
    const clear = h('button', 'tw-btn danger tw-wide', '🧹 Limpar chat');
    armed(clear, () => act('clear'));
    box.replaceChildren(h('div', 'w-title', 'Moderação'), h('div', 'tw-modes', ...rows), clear);
  },
});

// ---------------------------------------------------------------- ads: countdown, snooze, run one now
W['twitch-ads'] = widget({
  draw(box) {
    if (gate(box, 'Anúncios')) return;
    const a = snap.ads;
    if (!a) { box.replaceChildren(h('div', 'w-title', 'Anúncios'), h('div', 'empty', 'Anúncios disponíveis só para afiliados e parceiros')); return; }
    const now = Date.now();
    const running = a.lastAt && now < a.lastAt + a.duration * 1000;
    const main = running
      ? h('div', 'tw-ad running', h('small', null, 'Anúncio rodando'), h('b', null, clock(a.lastAt + a.duration * 1000 - now)))
      : a.nextAt > now
        ? h('div', 'tw-ad' + (a.nextAt - now < 120_000 ? ' soon' : ''), h('small', null, 'Próximo anúncio em'), h('b', null, clock(a.nextAt - now)))
        : h('div', 'tw-ad', h('small', null, 'Próximo anúncio'), h('b', null, '—'));
    const snooze = h('button', 'tw-btn', `⏰ Adiar 5 min (${a.snoozeCount} restantes)`);
    if (a.snoozeCount > 0 && a.nextAt > now) snooze.addEventListener('click', () => act('snooze')); else snooze.disabled = true;
    const runs = [30, 60, 90, 180].map((len) => { const b = h('button', 'tw-btn', len + 's'); armed(b, () => act('ad', { length: len })); return b; });
    const free = a.prerollFreeMs > 0 ? h('small', 'tw-note', 'Sem pre-roll por ' + clock(a.prerollFreeMs)) : null;
    box.replaceChildren(h('div', 'w-title', 'Anúncios'), main, snooze, h('div', 'tw-row tw-runs', h('small', null, 'Rodar agora:'), ...runs), free);
  },
});

// ---------------------------------------------------------------- alerts: follows, subs, bits, raids
const ICON = { follow: '❤️', sub: '⭐', resub: '⭐', gift: '🎁', cheer: '💎', raid: '🚀', ad: '📺', clip: '🎬', marker: '📍', online: '🔴', offline: '⚫' };

W['twitch-events'] = widget({
  key: () => JSON.stringify([snap?.events, snap?.signedIn, snap?.device, Math.floor(Date.now() / 30000)]),
  draw(box) {
    if (gate(box, 'Alertas')) return;
    const ev = snap.events || [];
    box.replaceChildren(h('div', 'w-title', 'Alertas'), ev.length
      ? h('div', 'tw-events', ...ev.map((e) => h('div', 'tw-ev ' + e.kind, h('span', 'tw-ev-ico', ICON[e.kind] || '•'),
        h('span', 'tw-ev-txt', h('b', null, e.name), e.detail ? h('small', null, e.detail) : null), h('small', 'tw-ev-time', ago(e.at)))))
      : h('div', 'empty', 'Nada ainda nesta sessão'));
  },
});

// ---------------------------------------------------------------- quick actions
W['twitch-actions'] = widget({
  key: () => JSON.stringify([snap?.signedIn, snap?.device, snap?.enabled, snap?.live, !!snap]),
  draw(box) {
    if (gate(box, 'Ações')) return;
    const b = (label, run) => { const e = h('button', 'tw-act', label); e.addEventListener('click', run); return e; };
    box.replaceChildren(h('div', 'tw-acts',
      b('🎬 Clipe', () => act('clip').then((ok) => ok && toast('Clipe criado'))),
      b('📍 Marcador', () => act('marker').then((ok) => ok && toast('Marcador na VOD'))),
      b('✏️ Título', () => askText(box, 'Título da live', snap.title, (v) => act('title', { text: v }))),
      b('🎮 Categoria', () => askText(box, 'Categoria', snap.game, (v) => act('game', { text: v })))));
  },
});
