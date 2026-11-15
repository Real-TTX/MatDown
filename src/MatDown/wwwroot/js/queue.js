// The queue page: the live progress of every row (asked every two seconds while the page is visible), the actions of a row and of the selection, and the queue as a
// whole (pause, pause for a while, resume, speed limit). A row that appears or goes (a download finished, someone added one) reloads the page, unless rows are
// selected: then the page waits until the selection is empty.
import { request, t, toast } from './util.js';

const root = document.querySelector('[data-queue]');
const INTERVAL = 2000;
let timer = 0;
let busy = false;

function rowOf(id) {
  return root?.querySelector(`tr[data-job="${id}"]`);
}

function setText(node, text) {
  if (node && node.textContent !== text) node.textContent = text;
}

function paint(row, data) {
  row.dataset.status = data.status;
  const pill = row.querySelector('[data-q-status]');
  if (pill) {
    setText(pill, data.statusText);
    pill.className = `mat-pill mat-pill--${data.tone}`;
  }

  const meter = row.querySelector('[data-q-meter]');
  if (meter) {
    meter.setAttribute('aria-valuenow', String(data.percent));
    const fill = meter.querySelector('.mat-meter__fill');
    if (fill) {
      fill.dataset.value = String(data.percent);
      fill.style.setProperty('--mat-meter', `${data.percent}%`);
    }
  }

  setText(row.querySelector('[data-q-percent]'), `${data.percent} %`);
  setText(row.querySelector('[data-q-size]'), data.sizeText);
  setText(row.querySelector('[data-q-speed]'), data.speedText || '–');
  setText(row.querySelector('[data-q-eta]'), data.etaText || '');
  setText(row.querySelector('[data-q-detail]'), data.detail ? ` · ${data.detail}` : '');

  const paused = data.status === 'Paused';
  const pause = row.querySelector('[data-action="pause"]');
  const resume = row.querySelector('[data-action="resume"]');
  if (pause) pause.hidden = paused || !['Queued', 'Fetching', 'Downloading'].includes(data.status);
  if (resume) resume.hidden = !paused;
}

function paintStatus(status) {
  setText(document.querySelector('[data-q-state]'), status.stateText);
  setText(document.querySelector('[data-q-limit]'), status.limitInForceKbps > 0 ? status.limitText.replace(/^[^:]*:\s*/, '') : status.limitText);
  setText(document.querySelector('[data-q-queued]'), String(status.queued));
  setText(document.querySelector('[data-q-running]'), String(status.running));
  const pauseAll = document.querySelector('[data-queue-pause]');
  const pauseFor = document.querySelector('[data-queue-pause-for]');
  const resumeAll = document.querySelector('[data-queue-resume]');
  if (pauseAll) pauseAll.hidden = status.paused;
  if (pauseFor) pauseFor.hidden = status.paused;
  if (resumeAll) resumeAll.hidden = !status.paused;
}

function selectedIds() {
  return [...(root?.querySelectorAll('[data-select-row]:checked') || [])].map(c => Number(c.value));
}

async function refresh() {
  if (busy || document.hidden || !root) return;
  busy = true;
  try {
    const data = await request('GET', '/live/queue');
    paintStatus(data.status);
    const shown = [...root.querySelectorAll('tr[data-job]')].map(r => Number(r.dataset.job));
    const now = data.rows.map(r => r.id);
    const same = shown.length === now.length && shown.every(id => now.includes(id));
    if (!same && selectedIds().length === 0 && !location.search.includes('q=')) {
      location.reload();
      return;
    }

    for (const row of data.rows) {
      const tr = rowOf(row.id);
      if (tr) paint(tr, row);
    }
  } catch (e) {
    // offline or signed out: the next round tries again (offline.js shows the network state)
  } finally {
    busy = false;
  }
}

async function act(action, ids, value) {
  if (ids.length === 0) return;
  try {
    await request('POST', '/live/queue/action', { ids, action, value });
    if (action === 'delete' || action === 'move') {
      location.reload();
      return;
    }

    await refresh();
  } catch (e) {
    toast(e.body?.error || t('Js.Queue.Failed'), 'danger');
  }
}

root?.addEventListener('click', e => {
  if (e.defaultPrevented) return; // a question of data-confirm is open: the toolkit clicks again after the answer
  const button = e.target.closest('[data-action]');
  if (button) {
    e.preventDefault();
    act(button.dataset.action, [Number(button.dataset.id)], button.dataset.value);
    return;
  }

  const bulk = e.target.closest('[data-bulk-action]');
  if (bulk) {
    e.preventDefault();
    act(bulk.dataset.bulkAction, selectedIds());
  }
});

root?.querySelector('[data-bulk-priority]')?.addEventListener('change', e => {
  const value = e.target.value;
  if (value) act('priority', selectedIds(), value).then(() => location.reload());
  e.target.value = '';
});

document.querySelector('[data-queue-pause]')?.addEventListener('click', async () => {
  await post('/live/queue/pause', { minutes: null }, t('Js.Queue.Paused'));
});

document.querySelector('[data-queue-pause-for]')?.addEventListener('change', async e => {
  const minutes = Number(e.target.value);
  e.target.value = '';
  if (minutes > 0) await post('/live/queue/pause', { minutes }, t('Js.Queue.PausedFor', minutes));
});

document.querySelector('[data-queue-resume]')?.addEventListener('click', async () => {
  await post('/live/queue/resume', undefined, t('Js.Queue.Resumed'));
});

document.querySelector('[data-speed-select]')?.addEventListener('change', async e => {
  await post('/live/queue/speed', { kbps: Number(e.target.value) }, t('Js.Queue.LimitSet'));
});

document.querySelector('[data-speed-form]')?.addEventListener('submit', e => e.preventDefault());

async function post(url, body, message) {
  try {
    await request('POST', url, body);
    toast(message, 'success');
    await refresh();
    document.dispatchEvent(new CustomEvent('md:status-changed'));
  } catch (e) {
    toast(t('Js.Queue.Failed'), 'danger');
  }
}

function start() {
  clearInterval(timer);
  timer = setInterval(refresh, INTERVAL);
}

document.addEventListener('visibilitychange', () => {
  if (!document.hidden) refresh();
});

if (root) start();
