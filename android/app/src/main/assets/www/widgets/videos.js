import { api, h, haptic, icon, t } from '../main.js';
import { W } from '../registry.js';

// ---------------------------------------------------------------- Videos (VideoBrowser in the agent)

// The phone is the remote, the computer (and the TV on its HDMI) plays: pick a YouTube video, a YouTube Music song or a
// Stremio title here and it starts there. The agent does the searching, so the phone only gets a short list; the
// thumbnails are the small ones (320 px) and load as they scroll in. While something plays a bar at the bottom shows it,
// and a tap on it opens the remote: position, ±10 s, play/pause, next, volume, the queue and what plays next.

const SOURCES = [
  { id: 'yt', icon: 'video', label: 'w.videos.yt' },
  { id: 'music', icon: 'music', label: 'w.videos.music' },
  { id: 'movie', icon: 'clapperboard', label: 'w.videos.movies' },
  { id: 'series', icon: 'tv', label: 'w.videos.series' },
  { id: 'anime', icon: 'star', label: 'w.videos.anime' },
];
// the chips under the search box: a topic is searched by its name in the panel language
const TOPICS = {
  yt: ['home', 'music', 'news', 'sports', 'comedy', 'cooking', 'docs', 'kids', 'gaming', 'live'],
  music: ['hits', 'rock', 'pop', 'latin', 'electronic', 'chill', 'hiphop'],
  movie: [['popular', 'top'], ['topRated', 'imdbRating']],
  series: [['popular', 'top'], ['topRated', 'imdbRating']],
  anime: [['trending', 'kitsu-anime-trending'], ['popular', 'kitsu-anime-popular'], ['topRated', 'kitsu-anime-rating'], ['airing', 'kitsu-anime-airing']],
};
const topicLabel = (src, tp) => t('w.videos.' + (src === 'yt' ? 't.' : src === 'music' ? 'g.' : '') + (Array.isArray(tp) ? tp[0] : tp));

/** "4:12" from seconds. */
export function clock(s) {
  s = Math.max(0, Math.floor(+s || 0));
  const hh = Math.floor(s / 3600), m = Math.floor((s % 3600) / 60), ss = String(s % 60).padStart(2, '0');
  return hh ? `${hh}:${String(m).padStart(2, '0')}:${ss}` : `${m}:${ss}`;
}
export const thumb = (v, big) => v.img ? (big ? String(v.img).replace(/=w\d+-h\d+/, '=w544-h544') : v.img)
  : `https://i.ytimg.com/vi/${encodeURIComponent(v.id)}/${big ? 'hqdefault' : 'mqdefault'}.jpg`;

function img(src, cls) {
  const wrap = h('div', cls);
  const i = h('img');
  i.alt = ''; i.decoding = 'async'; i.loading = 'lazy';
  i.addEventListener('error', () => i.remove(), { once: true });
  i.src = src;
  wrap.append(i);
  return wrap;
}

W.videos = {
  needs: ['tick'],
  create(box, { o }) {
    let src = 'yt', topic = 0, query = '', turn = 0, token = null, more = null, state = null, lastPoll = 0, remoteOpen = false;
    const tabs = h('div', 'vd-tabs');
    const input = h('input', 'vd-q');
    input.type = 'search'; input.enterKeyHint = 'search'; input.autocomplete = 'off'; input.placeholder = t('w.videos.search');
    const search = h('label', 'vd-search', icon('search'), input);
    const chips = h('div', 'vd-chips');
    const body = h('div', 'vd-body');
    const nowBar = h('div', 'vd-now');
    const remote = h('div', 'vd-remote');
    const sheet = h('div', 'vd-sheet');
    const pill = h('div', 'vd-pill');
    box.append(h('div', 'vd-top', o.title ? h('b', 'vd-name', o.title) : null, tabs, search), chips, body, nowBar, sheet, remote, pill);

    // ---- talking to the agent
    const q = (params) => Object.entries(params).filter(([, v]) => v != null && v !== '')
      .map(([k, v]) => `${k}=${encodeURIComponent(typeof v === 'object' ? JSON.stringify(v) : v)}`).join('&');
    let pillTimer = 0;
    function say(text, ms) {
      pill.replaceChildren(icon('check'), h('b', null, text), ms != null ? h('em', null, `${ms} ms`) : null);
      pill.classList.add('on');
      clearTimeout(pillTimer);
      pillTimer = setTimeout(() => pill.classList.remove('on'), 2200);
    }
    async function send(path, params, done) {
      haptic();
      const at = performance.now();
      try {
        const r = await api(`/videos/${path}?${q(params)}`, 'POST', 6000);
        if (done) say(done, Math.round(performance.now() - at));
        poll(true);
        return r;
      } catch (_) { say(t('w.videos.failed')); return null; }
    }
    const play = (v) => send('play', { item: v }, t('w.videos.onTv'));

    // ---- the header
    function drawTabs() {
      tabs.replaceChildren(...SOURCES.map((s) => {
        const b = h('button', 'vd-tab' + (s.id === src ? ' on' : ''), icon(s.icon), h('span', null, t(s.label)));
        b.addEventListener('click', () => { if (src === s.id) return; src = s.id; topic = 0; input.value = ''; query = ''; drawTabs(); load(); });
        return b;
      }));
      chips.replaceChildren(...TOPICS[src].map((tp, i) => {
        const b = h('button', 'vd-chip' + (i === topic && !query ? ' on' : ''), topicLabel(src, tp));
        b.addEventListener('click', () => { topic = i; query = ''; input.value = ''; drawTabs(); load(); });
        return b;
      }));
    }
    input.addEventListener('keydown', (e) => {
      if (e.key !== 'Enter') return;
      query = input.value.trim();
      input.blur();
      drawTabs();
      load();
    });

    // ---- the lists
    function card(v) {
      const length = v.d === 'LIVE' ? h('span', 'vd-d live', t('w.videos.t.live')) : v.d ? h('span', 'vd-d', v.d) : null;
      const progress = v.pos > 0 && v.dur > 0 ? h('i', 'vd-prog') : null;
      if (progress) progress.style.width = Math.min(100, (v.pos / v.dur) * 100) + '%';
      const art = img(thumb(v), 'vd-th');
      art.append(...[length, progress].filter(Boolean));
      const meta = [v.c, v.al, v.v, v.p].filter(Boolean).join(' · ');
      const b = h('button', 'vd-card' + (v.s === 'ytm' ? ' song' : ''), art, h('div', 'vd-txt', h('b', null, v.t), h('small', null, meta)));
      b.addEventListener('click', () => { b.classList.add('press'); setTimeout(() => b.classList.remove('press'), 150); play(v); });
      b.addEventListener('contextmenu', (e) => { e.preventDefault(); videoSheet(v); });
      const dots = h('span', 'vd-more', '⋮');
      dots.addEventListener('click', (e) => { e.stopPropagation(); videoSheet(v); });
      b.append(dots);
      return b;
    }
    function poster(m) {
      const art = img(m.img, 'vd-poster');
      const b = h('button', 'vd-po', art, h('b', null, m.t), h('small', null, [m.year, m.rating && '★ ' + m.rating].filter(Boolean).join(' · ')));
      b.addEventListener('click', () => stremioSheet(m));
      return b;
    }
    const skeleton = (n, cls) => Array.from({ length: n }, () => h('div', 'vd-skel ' + cls));
    function show(nodes, grid) {
      const g = h('div', 'vd-grid ' + grid, ...nodes);
      body.replaceChildren(g);
      return g;
    }
    function empty(text) { body.replaceChildren(h('div', 'vd-empty', text)); }

    async function load() {
      const mine = ++turn;
      more = null;
      body.scrollTop = 0;
      try {
        if (src === 'yt' && !query && topic === 0) return await home(mine);
        if (src === 'yt' || src === 'music') {
          show(skeleton(8, src === 'music' ? 'song' : 'video'), src === 'music' ? 'songs' : 'videos');
          const words = query || topicLabel(src, TOPICS[src][topic]);
          const r = await api(`/videos/${src === 'yt' ? 'search' : 'music'}?${q({ q: words })}`, 'GET', 12000);
          if (mine !== turn) return;
          if (!r.items?.length) return empty(t('w.videos.none'));
          const g = show(r.items.map(card), src === 'music' ? 'songs' : 'videos');
          token = r.token;
          if (token) more = async () => {
            const n = await api(`/videos/search?${q({ q: words, token })}`, 'GET', 12000);
            if (mine !== turn) return;
            g.append(...(n.items || []).map(card));
            token = n.token;
            if (!token) more = null;
          };
          return;
        }
        show(skeleton(14, 'poster'), 'posters');
        const cat = query ? '' : TOPICS[src][topic][1];
        let skip = 0;
        const page = () => api(`/videos/catalog?${q({ kind: src, cat, q: query, skip })}`, 'GET', 12000);
        const r = await page();
        if (mine !== turn) return;
        if (!r.items?.length) return empty(t('w.videos.none'));
        const g = show(r.items.map(poster), 'posters');
        skip = r.items.length;
        if (!query) more = async () => {
          const n = await page();
          if (mine !== turn || !n.items?.length) { more = null; return; }
          skip += n.items.length;
          g.append(...n.items.map(poster));
        };
      } catch (_) { if (mine === turn) empty(t('w.videos.failed')); }
    }
    async function home(mine) {
      show(skeleton(8, 'video'), 'videos');
      const r = await api('/videos/home', 'GET', 12000);
      if (mine !== turn) return;
      const parts = [];
      const section = (title, list) => { if (list?.length) parts.push(h('h4', 'vd-h', title), h('div', 'vd-grid videos', ...list.map(card))); };
      section(t('w.videos.resume'), r.resume);
      section(t('w.videos.channels'), r.channels);
      section(t('w.videos.recent'), (r.recent || []).filter((x) => !(r.resume || []).some((y) => y.id === x.id)).slice(0, 8));
      if (!parts.length) return empty(t('w.videos.empty'));
      body.replaceChildren(...parts);
    }
    // the next page when the end of the list comes near
    let busy = false;
    body.addEventListener('scroll', async () => {
      if (!more || busy || body.scrollTop + body.clientHeight < body.scrollHeight - 500) return;
      busy = true;
      try { await more(); } catch (_) { more = null; }
      busy = false;
    }, { passive: true });

    // ---- the sheets
    function openSheet(head, options) {
      sheet.replaceChildren(head, h('div', 'vd-opts', ...options.map(([ic, text, fn, main]) => {
        const b = h('button', 'vd-opt' + (main ? ' main' : ''), icon(ic), h('span', null, text));
        b.addEventListener('click', () => { closeSheet(); fn(); });
        return b;
      })));
      sheet.classList.add('on');
    }
    function closeSheet() { sheet.classList.remove('on'); }
    body.addEventListener('click', closeSheet);
    function videoSheet(v) {
      const opts = [
        ['play', t('w.videos.playTv'), () => play(v), true],
        ['skip-forward', t('w.videos.playNext'), () => send('queue', { item: v, next: true }, t('w.videos.queued'))],
        ['plus', t('w.videos.addQueue'), () => send('queue', { item: v }, t('w.videos.queued'))],
      ];
      if (v.ch) opts.push(['star', t('w.videos.follow', { name: v.c }), () => send('follow', { ch: v.ch, name: v.c }, t('w.videos.following', { name: v.c }))]);
      opts.push(['external-link', t('w.videos.openPc'),
        () => send('open', { url: (v.s === 'ytm' ? 'https://music.youtube.com/watch?v=' : 'https://www.youtube.com/watch?v=') + v.id, browser: true }, t('w.videos.opened'))]);
      openSheet(h('div', 'vd-head', img(thumb(v), 'vd-th'), h('div', null, h('b', null, v.t), h('small', null, v.c || ''))), opts);
    }
    function stremioSheet(m) {
      openSheet(h('div', 'vd-head', img(m.img, 'vd-poster'), h('div', null, h('b', null, m.t), h('small', null, [m.year, m.rating && '★ ' + m.rating].filter(Boolean).join(' · ')))), [
        ['external-link', t('w.videos.openStremio'), () => send('open', { url: `stremio:///detail/${m.type}/${m.id}` }, t('w.videos.opened')), true],
        ['play', t('w.videos.trailer'), async () => {
          try {
            const r = await api(`/videos/search?${q({ q: `${m.t} ${m.year || ''} trailer` })}`, 'GET', 12000);
            if (r.items?.[0]) play(r.items[0]); else say(t('w.videos.noTrailer'));
          } catch (_) { say(t('w.videos.failed')); }
        }],
      ]);
    }

    // ---- what plays on the computer
    const playing = () => state && state.item && state.state !== 'stopped';
    const status = () => ({ opening: t('w.videos.opening'), loading: t('w.videos.loading'), paused: t('w.videos.paused'),
      playing: t('w.videos.onTv'), outside: t('w.videos.outside'), error: t('w.videos.error') })[state.state] || '';
    function drawNow() {
      box.classList.toggle('vd-playing', !!playing());
      if (!playing()) { nowBar.replaceChildren(); if (remoteOpen) closeRemote(); return; }
      const v = state.item;
      const bar = h('i', 'vd-bar');
      bar.style.width = state.dur ? Math.min(100, (state.t / state.dur) * 100) + '%' : '0';
      const pp = h('button', 'vd-rb big', icon(state.state === 'paused' ? 'play' : 'pause'));
      pp.addEventListener('click', (e) => { e.stopPropagation(); toggle(); });
      const next = h('button', 'vd-rb', icon('skip-forward'));
      next.addEventListener('click', (e) => { e.stopPropagation(); send('control', { a: 'next' }); });
      nowBar.replaceChildren(img(thumb(v), 'vd-th' + (v.img ? ' sq' : '')), h('div', 'vd-txt', h('b', null, v.t), h('small', null, [v.c, status()].filter(Boolean).join(' · '))), pp, next, bar);
      if (remoteOpen) drawRemote();
    }
    function toggle() {
      const paused = state.state === 'paused';
      state.state = paused ? 'playing' : 'paused';
      drawNow();
      send('control', { a: paused ? 'play' : 'pause' });
    }
    nowBar.addEventListener('click', () => { remoteOpen = true; remote.classList.add('on'); drawRemote(); loadUpNext(); });

    let seeking = false, upNextOf = '', upNext = [];
    const seek = h('input', 'vd-seek');
    seek.type = 'range'; seek.min = '0'; seek.step = '1';
    const fill = () => seek.style.setProperty('--p', (100 * seek.value / (+seek.max || 1)).toFixed(1) + '%');
    seek.addEventListener('input', () => { seeking = true; fill(); });
    seek.addEventListener('change', () => { send('control', { a: 'seek', value: seek.value }); setTimeout(() => { seeking = false; }, 1500); });
    function rb(ic, fn, cls = '') { const b = h('button', 'vd-rb ' + cls, icon(ic)); b.addEventListener('click', fn); return b; }
    function drawRemote() {
      if (!playing()) return;
      const v = state.item;
      if (!seeking) { seek.max = String(Math.max(1, Math.floor(state.dur || 1))); seek.value = String(Math.floor(state.t || 0)); fill(); }
      const back10 = rb('rotate-ccw', () => send('control', { a: 'skip', value: -10 }));
      const fwd10 = rb('fast-forward', () => send('control', { a: 'skip', value: 10 }));
      const list = (title, items, removable) => items.length ? [h('h4', 'vd-h', title), ...items.slice(0, 12).map((x, i) => {
        const row = h('button', 'vd-row', img(thumb(x), 'vd-th' + (x.img ? ' sq' : '')), h('div', 'vd-txt', h('b', null, x.t), h('small', null, x.c || '')));
        row.addEventListener('click', () => (removable ? send('control', { a: 'unqueue', index: i }) : play(x)));
        if (removable) row.append(icon('x'));
        return row;
      })] : [];
      const close = h('button', 'vd-close', icon('chevron-down'));
      close.addEventListener('click', closeRemote);
      remote.replaceChildren(close,
        img(thumb(v, true), 'vd-art' + (v.img ? ' sq' : '')),
        h('div', 'vd-ctl',
          h('b', 'vd-rt', v.t), h('small', null, [v.c, status()].filter(Boolean).join(' · ')),
          seek, h('div', 'vd-times', h('span', null, clock(seeking ? seek.value : state.t)), h('span', null, state.dur ? clock(state.dur) : '--:--')),
          h('div', 'vd-btns', back10, rb(state.state === 'paused' ? 'play' : 'pause', toggle, 'big'), fwd10, rb('skip-forward', () => send('control', { a: 'next' }))),
          h('div', 'vd-btns small',
            rb('volume-1', () => send('control', { a: 'volume', value: (state.vol ?? 50) - 10 })),
            h('span', 'vd-vol', String(state.vol ?? '')),
            rb(state.mute ? 'volume-x' : 'volume-2', () => send('control', { a: 'volume', value: (state.vol ?? 50) + 10 })),
            h('button', 'vd-tog' + (state.auto ? ' on' : ''), t('w.videos.auto')),
            h('button', 'vd-tog', t('w.videos.stop')),
            h('button', 'vd-tog', t('w.videos.close')))),
        h('div', 'vd-side', ...list(t('w.videos.queue'), state.queue || [], true), ...list(t('w.videos.upNext'), upNext, false)));
      const [auto, stop, quit] = remote.querySelectorAll('.vd-tog');
      auto.addEventListener('click', () => send('control', { a: 'auto' }));
      stop.addEventListener('click', () => send('control', { a: 'stop' }));
      quit.addEventListener('click', () => send('control', { a: 'close' }));
    }
    async function loadUpNext() {
      const id = state?.item?.id;
      if (!id || id === upNextOf) return;
      upNextOf = id;
      try { upNext = ((await api(`/videos/related?${q({ id })}`, 'GET', 12000)).items || []).filter((x) => x.id !== id); } catch (_) { upNext = []; }
      if (remoteOpen) drawRemote();
    }
    function closeRemote() { remoteOpen = false; remote.classList.remove('on'); }

    // the state: every second with the remote open, every 3 s while something plays, every 10 s otherwise
    async function poll(now) {
      const every = remoteOpen ? 1000 : playing() ? 3000 : 10000;
      if (!now && Date.now() - lastPoll < every) return;
      lastPoll = Date.now();
      try {
        const s = await api('/videos/state', 'GET', 4000);
        const msgBefore = state?.msg;
        state = s;
        if (s.msg && s.msg !== msgBefore) say(t(s.msg === 'embed' ? 'w.videos.outside' : 'w.videos.error'));
        drawNow();
        if (remoteOpen) loadUpNext();
      } catch (_) {}
    }

    drawTabs();
    load();
    poll(true);
    return { update: () => poll(false), destroy: () => { turn++; clearTimeout(pillTimer); } };
  },
};
