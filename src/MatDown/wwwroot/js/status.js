// The state of the queue in the menu (every page): the speed of the moment or "paused", the limit in force and the number of downloads on the menu item. Asked every
// five seconds while the page is visible; at once after a change of the queue page (md:status-changed).
import { request } from './util.js';

const box = document.querySelector('[data-speed-box]');
const INTERVAL = 5000;
let busy = false;

function setText(node, text) {
  if (node && node.textContent !== text) node.textContent = text;
}

async function refresh() {
  if (!box || busy || document.hidden) return;
  busy = true;
  try {
    const s = await request('GET', '/live/status');
    box.dataset.paused = s.paused ? 'true' : 'false';
    setText(box.querySelector('[data-speed-now]'), s.stateText);
    setText(box.querySelector('[data-speed-limit]'), s.limitText);
    const icon = box.querySelector('.md-speed__icon use');
    if (icon) icon.setAttribute('href', s.paused ? '#mat-i-pause' : '#mat-i-download');
    const badge = document.querySelector('[data-menu-queue]');
    if (badge) {
      badge.textContent = s.count > 99 ? '99+' : String(s.count);
      badge.hidden = s.count === 0;
    }
  } catch {
    // offline or signed out: the next round tries again
  } finally {
    busy = false;
  }
}

if (box) {
  setInterval(refresh, INTERVAL);
  document.addEventListener('visibilitychange', () => { if (!document.hidden) refresh(); });
  document.addEventListener('md:status-changed', refresh);
}
