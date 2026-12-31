// Progressive enhancement for a normal text field. Recognition only emits input,
// so draft tracking, validation and sending remain with the existing composer.
const controls = new WeakMap();

export function initialize(button, inputId, reference) {
 dispose(button);
 const Recognition = window.SpeechRecognition || window.webkitSpeechRecognition;
 const field = document.getElementById(inputId);
 if (!window.isSecureContext || !Recognition || !field) return false;
 let available = true, session = null, disposed = false, inserting = false, lastState = null;
 const notify = (state = null) => {
  lastState = state;
  if (!disposed) reference.invokeMethodAsync('Changed', available, !!session, state).catch(() => cleanup());
 };
 const finish = (state = null, abort = true) => {
  const current = session;
  session = null;
  if (current) {
   current.recognition.onresult = current.recognition.onerror = current.recognition.onend = null;
   if (abort) try { current.recognition.abort(); } catch { /* Already ended. */ }
  }
  notify(state);
 };
 const cancel = () => finish();
 const edited = () => { if (!inserting && (session || lastState)) cancel(); };
 const visibility = () => { if (document.hidden) cancel(); };
 const keydown = event => { if (event.key === 'Escape' && session) { event.preventDefault(); cancel(); } };
 const click = () => {
  if (disposed || !available || button.disabled || field.disabled || field.readOnly || !field.isConnected) return;
  if (session) {
   if (session.stopping) { cancel(); return; }
   session.stopping = true;
   notify('stopping');
   try { session.recognition.stop(); } catch { cancel(); }
   return;
  }
  try {
   const recognition = new Recognition();
   const current = { recognition, value: field.value, start: field.selectionStart, end: field.selectionEnd, seen: new Set(), received: false, stopping: false };
   session = current;
   recognition.lang = button.dataset.language || document.documentElement.lang || 'zh-CN';
   recognition.continuous = false;
   recognition.interimResults = false;
   recognition.onresult = event => {
    if (session !== current) return;
    // Never overwrite typing, a submitted draft, or another conversation.
    if (!field.isConnected || button.disabled || field.value !== current.value) { cancel(); return; }
    let text = '';
    for (let i = event.resultIndex; i < event.results.length; i++) {
     if (event.results[i].isFinal && !current.seen.has(i)) {
      current.seen.add(i);
      text += event.results[i][0].transcript;
     }
    }
    if (!text) return;
    const length = current.value.length - (current.end - current.start) + text.length;
    if (field.maxLength >= 0 && length > field.maxLength) { finish('limit'); return; }
    field.setRangeText(text, current.start, current.end, 'end');
    current.value = field.value;
    current.start = current.end = field.selectionEnd;
    current.received = true;
    inserting = true;
    try { field.dispatchEvent(new Event('input', { bubbles: true })); }
    finally { inserting = false; }
   };
   recognition.onerror = event => {
    if (session !== current) return;
    const blocked = ['not-allowed', 'service-not-allowed', 'language-not-supported'].includes(event.error);
    if (blocked) available = false;
    finish(event.error === 'aborted' ? null : event.error === 'no-speech' ? 'no-speech' : event.error === 'not-allowed' ? 'not-allowed' : 'unavailable');
   };
   recognition.onend = () => { if (session === current) finish(current.received ? null : 'no-speech', false); };
   // Start within the browser click gesture, without a server round trip.
   recognition.start();
   if (session === current) notify('listening');
  } catch {
   available = false;
   finish('unavailable');
  }
 };
 const observer = new MutationObserver(() => {
  if (!button.isConnected || !field.isConnected) cleanup();
  else if (button.disabled && session) cancel();
 });
 const cleanup = () => {
  if (disposed) return;
  disposed = true;
  finish();
  observer.disconnect();
  button.removeEventListener('click', click);
  field.removeEventListener('input', edited);
  field.removeEventListener('compositionstart', cancel);
  document.removeEventListener('visibilitychange', visibility);
  document.removeEventListener('keydown', keydown);
  window.removeEventListener('pagehide', cancel);
  controls.delete(button);
 };
 button.addEventListener('click', click);
 field.addEventListener('input', edited);
 field.addEventListener('compositionstart', cancel);
 document.addEventListener('visibilitychange', visibility);
 document.addEventListener('keydown', keydown);
 window.addEventListener('pagehide', cancel);
 observer.observe(document.body, { childList: true, subtree: true, attributes: true, attributeFilter: ['disabled'] });
 controls.set(button, cleanup);
 return true;
}

export function dispose(button) { controls.get(button)?.(); }
