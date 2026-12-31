// Local presentation only: no login values or business data are read or stored.
const controllers = new WeakMap();
export function initialize(host) {
    if (!host || controllers.has(host)) return;
    const carousel = host.querySelector('[data-carousel]');
    const slides = [...carousel.querySelectorAll('[data-slide]')];
    const choices = [...carousel.querySelectorAll('[data-scene]')];
    const reduced = matchMedia('(prefers-reduced-motion: reduce)');
    const compact = matchMedia('(max-width: 760px)');
    const abort = new AbortController();
    const options = { signal: abort.signal };
    let current = 0, paused = reduced.matches, hovered = carousel.matches(':hover'), timer, pointerPause;
    const show = (index, announce = false) => {
        current = index;
        slides.forEach((slide, i) => {
            slide.toggleAttribute('data-active', i === current);
            slide.setAttribute('aria-hidden', String(i !== current));
            slide.inert = i !== current;
        });
        choices.forEach((button, i) => button.setAttribute('aria-current', String(i === current)));
        if (announce) carousel.querySelector('[data-announcement]').textContent = slides[current].getAttribute('aria-label');
    };
    const schedule = () => {
        clearTimeout(timer);
        const enabled = !paused && !compact.matches;
        const running = enabled && !hovered && !document.hidden;
        carousel.dataset.rotating = String(enabled);
        if (running) timer = setTimeout(() => { show((current + 1) % slides.length); schedule(); }, 9000);
    };
    const pause = () => { paused = true; schedule(); };
    carousel.addEventListener('mouseenter', () => { hovered = true; schedule(); }, options);
    carousel.addEventListener('mouseleave', () => { hovered = false; schedule(); }, options);
    carousel.addEventListener('pointerdown', event => {
        pointerPause = event.target.closest('[data-rotation]') ? !paused : undefined;
    }, options);
    carousel.addEventListener('focusin', pause, options);
    carousel.addEventListener('click', event => {
        const choice = event.target.closest('[data-scene]');
        if (choice) { pause(); show(Number(choice.dataset.scene), true); }
        if (event.target.closest('[data-rotation]')) { paused = pointerPause ?? !paused; pointerPause = undefined; schedule(); }
    }, options);
    const form = host.querySelector('form');
    form.addEventListener('focusin', pause, options);
    form.addEventListener('input', pause, options);
    document.addEventListener('visibilitychange', schedule, options);
    reduced.addEventListener('change', () => { if (reduced.matches) pause(); else schedule(); }, options);
    compact.addEventListener('change', schedule, options);
    const labels = new MutationObserver(() => {
        const announcement = carousel.querySelector('[data-announcement]');
        if (announcement.textContent) announcement.textContent = slides[current].getAttribute('aria-label');
    });
    labels.observe(carousel.querySelector('.scenario-slides'), { subtree: true, attributes: true, attributeFilter: ['aria-label'] });
    show(0);
    if (form.contains(document.activeElement)) paused = true;
    schedule();
    controllers.set(host, () => { clearTimeout(timer); labels.disconnect(); abort.abort(); });
}
export function dispose(host) { controllers.get(host)?.(); controllers.delete(host); }
