// The page "Add": says what the first line of the sources is while it is typed (the server decides: /live/detect), so a person sees that a video goes to yt-dlp
// and an MD5 to Anna's Archive before adding.
import { debounce, request, t } from './util.js';

const form = document.querySelector('[data-add-form]');
const source = form?.querySelector('textarea[name="Source"]');
const out = form?.querySelector('[data-detect-out]');

const detect = debounce(async () => {
  const lines = (source.value || '').split('\n').map(l => l.trim()).filter(Boolean);
  if (lines.length === 0) {
    out.textContent = '';
    return;
  }

  try {
    const answer = await request('GET', `/live/detect?source=${encodeURIComponent(lines[0])}`);
    const what = answer.name ? t('Js.Add.Detected', answer.name) : t('Js.Add.Unknown');
    out.textContent = lines.length > 1 ? `${what} ${t('Js.Add.Lines', lines.length)}` : what;
  } catch {
    out.textContent = '';
  }
}, 300);

source?.addEventListener('input', detect);
if (source?.value) detect();
