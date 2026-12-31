// The document remains the only message scroller. No position or message data is persisted.
const controls = new WeakMap();

export function attach(root, targetId, callback, messageId = null) {
 detach(root);
 const target = document.getElementById(targetId), button = root.querySelector('button');
 if (!target || !button) return;
 let following = false, frame = 0, pendingContent = false, lastScrollY = window.scrollY, anchor = null, loadingEarlier = false;
 const nearBottom = () => target.getBoundingClientRect().bottom <= window.innerHeight + 96;
 const show = () => {
  const bounds = target.getBoundingClientRect();
  root.style.left = `${Math.max(28, Math.min(window.innerWidth - 28, bounds.left + bounds.width / 2))}px`;
  const composer = target.querySelector('[data-composer-dock]');
  root.style.bottom = `${Math.max(24, (composer?.getBoundingClientRect().height || 0) + 16)}px`;
  button.hidden = nearBottom();
 };
 const bottom = () => {
  window.scrollTo({ top: Math.max(0, target.getBoundingClientRect().bottom + window.scrollY - window.innerHeight + 16), behavior: 'instant' });
  lastScrollY = window.scrollY;
 };
 const schedule = changed => {
  pendingContent ||= changed;
  if (frame) return;
  frame = requestAnimationFrame(() => {
   frame = 0;
   if (pendingContent && anchor) {
    const item = target.querySelector(`[data-scroll-anchor="${anchor.id}"]`);
    if (item) window.scrollBy({ top: item.getBoundingClientRect().top - anchor.top, behavior: 'instant' });
    anchor = null; lastScrollY = window.scrollY;
   } else if (pendingContent && following) bottom();
   pendingContent = false;
   show();
  });
 };
 const requestEarlier = () => {
  const loader = target.querySelector('[data-history-loader]');
  if (!callback || loadingEarlier || anchor || !loader || loader.getBoundingClientRect().bottom < 0 || loader.getBoundingClientRect().top > window.innerHeight) return;
  loadingEarlier = true;
  callback.invokeMethodAsync('RequestEarlier').catch(() => {}).finally(() => { loadingEarlier = false; });
 };
 const preserve = (keepFollowing = false) => {
  if (anchor || keepFollowing && following) return;
  following = false;
  const items = [...target.querySelectorAll('[data-scroll-anchor]')];
  // Prefer the content being read, not a sliver of the preceding bubble at the top.
  const middle = window.innerHeight / 2;
  const item = items.find(el => { const box = el.getBoundingClientRect(); return box.top <= middle && box.bottom > middle; })
   || items.find(el => el.getBoundingClientRect().bottom > 0);
  if (item) anchor = { id: item.dataset.scrollAnchor, top: item.getBoundingClientRect().top };
 };
 const scroll = () => {
  // Layout growth can fire scroll events before Blazor reports the new content.
  // Only upward movement opts out; being displaced by a growing reply does not.
  if (window.scrollY < lastScrollY - 1) { following = false; requestEarlier(); }
  else if (nearBottom()) following = true;
  lastScrollY = window.scrollY;
  schedule(false);
 };
 const resize = () => schedule(true);
 const jump = () => { following = true; bottom(); show(); };
 const cleanup = () => {
  window.removeEventListener('scroll', scroll);
  window.removeEventListener('resize', resize);
  button.removeEventListener('click', jump);
  observer.disconnect(); sizeObserver.disconnect();
  if (frame) cancelAnimationFrame(frame);
  controls.delete(root);
 };
 // Clean up even if a server circuit disconnects before component disposal runs.
 const observer = new MutationObserver(() => { if (!root.isConnected) cleanup(); });
 const sizeObserver = new ResizeObserver(() => schedule(false));
 observer.observe(document.body, { childList: true, subtree: true });
 sizeObserver.observe(target);
 window.addEventListener('scroll', scroll, { passive: true });
 window.addEventListener('resize', resize, { passive: true });
 button.addEventListener('click', jump);
 const mentioned = messageId ? target.querySelector(`[id="message-${messageId}"]`) : null;
 following = !mentioned;
 if (mentioned) { mentioned.scrollIntoView({ block: 'center', behavior: 'instant' }); lastScrollY = window.scrollY; }
 else bottom();
 show();
 controls.set(root, { cleanup, preserve, changed: () => schedule(true) });
}

export function preservePosition(root, keepFollowing = false) { controls.get(root)?.preserve(keepFollowing); }
export function contentChanged(root) { controls.get(root)?.changed(); }
export function detach(root) { controls.get(root)?.cleanup(); }
