import { D, api, bridge, h, haptic, icon, t } from '../main.js';
import { W } from '../registry.js';

// ---------------------------------------------------------------- Update (POST /api/phone/update in the agent)

// One tap updates everything: the computer looks for a new release now and installs its own part (it restarts by
// itself), and the phone downloads its new app from the same release and opens Android's installer on it, over Wi-Fi
// too. The tile shows both versions and, when the computer already knows of a newer one, says so in green.

let busy = false;
const listeners = new Set();
let phase = '', detail = '';
const set = (p, d = '') => { phase = p; detail = d; for (const f of listeners) f(); };

// the app reports its download: "downloading", "install" (Android's installer is open) or "failed"
window.onAppUpdate = (s) => set(s === 'install' ? 'install' : s === 'failed' ? 'failed' : 'phone');

/** Runs the update; also called by the status bar's "new version" notice. */
export async function updateApp() {
  if (busy) return;
  busy = true;
  haptic();
  set('checking');
  try {
    const r = await api('/phone/update', 'POST', 30000);
    const phone = r.appUpdate && r.apk && bridge?.installUpdate ? bridge.installUpdate(r.apk) : false;
    if (phone) set('phone', r.latest);
    else if (r.agentUpdate) set('pc', r.latest);
    else if (r.error) set('failed');
    else set('done', r.latest || r.agentVersion);
  } catch (_) {
    set('failed');
  } finally {
    busy = false;
  }
}

W.update = {
  needs: ['state'],
  create(box) {
    const ico = h('div', 'up-ico', icon('download'));
    const title = h('div', 'up-t', t('w.update.title'));
    const sub = h('div', 'up-s');
    const btn = h('button', 'up', ico, h('div', 'up-txt', title, sub));
    btn.addEventListener('click', (e) => { e.stopPropagation(); updateApp(); });
    box.append(btn);
    const agentVersion = () => D.state?.agentVersion || '…';
    const render = () => {
      const u = D.state?.update;
      const phoneV = bridge?.version?.() || '';
      btn.className = 'up' + (phase ? ' ' + phase : u ? ' new' : '');
      title.textContent = {
        checking: t('w.update.checking'), pc: t('w.update.pc'), phone: t('w.update.phone'), install: t('w.update.install'),
        failed: t('w.update.failed'), done: t('w.update.upToDate'),
      }[phase] || (u ? t('w.update.available', { version: u.latest }) : t('w.update.title'));
      sub.textContent = [D.state?.host && phase !== 'failed' ? t('w.update.pcV', { version: (phase === 'pc' && detail) || agentVersion() }) : '',
        phoneV ? t('w.update.phoneV', { version: phoneV }) : ''].filter(Boolean).join(' · ');
    };
    listeners.add(render);
    render();
    return { update: render, destroy: () => listeners.delete(render) };
  },
};
