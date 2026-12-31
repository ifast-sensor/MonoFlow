// Use Blazor's connection states and retry APIs; this only controls the localized UI.
(() => {
    const modal = document.getElementById('components-reconnect-modal');
    const buttons = [...modal.querySelectorAll('button')];
    let busy = false, currentState = null;
    let statusCheck = null, lastStatusCheck = 0, stateVersion = 0;
    async function checkService(version) {
        if (statusCheck || Date.now() - lastStatusCheck < 10000) return;
        const controller = new AbortController();
        statusCheck = controller; lastStatusCheck = Date.now();
        const timeout = setTimeout(() => controller.abort(), 3000);
        try {
            const response = await fetch('/service-status', {cache:'no-store', signal:controller.signal});
            // Never render the server response body, paths, exception text or arbitrary status messages.
            if (version === stateVersion && modal.open) {
                if (response.status === 503 || response.ok && (await response.json()).maintenance) modal.dataset.serviceUnavailable = 'true';
                else delete modal.dataset.serviceUnavailable;
            }
        } catch { /* A network failure is not proof of server maintenance; retain ordinary reconnect text. */ }
        finally { clearTimeout(timeout); if (statusCheck === controller) statusCheck = null; }
    }
    function display(state) {
        if (currentState === state) return;
        currentState = state;
        if (state === 'hide') {
            stateVersion++;
            statusCheck?.abort(); statusCheck = null; lastStatusCheck = 0;
            delete modal.dataset.serviceUnavailable;
            modal.close();
        } else {
            if (!modal.open) modal.showModal();
            void checkService(stateVersion);
        }
    }
    function show(state) {
        const className = `components-reconnect-${state}`;
        if (modal.className !== className) modal.className = className;
        display(state);
    }
    // .NET 8 updates CSS classes only. A closed <dialog> needs showModal(), even
    // when its children have visible styles. Do not mutate classes in this observer.
    const states = ['show', 'hide', 'retrying', 'failed', 'rejected', 'paused', 'resume-failed'];
    function syncState() {
        const state = states.find(value => modal.classList.contains(`components-reconnect-${value}`));
        if (state) display(state);
    }
    new MutationObserver(syncState).observe(modal, {attributes:true, attributeFilter:['class']});
    syncState();
    modal.addEventListener('cancel', event => event.preventDefault());
    modal.addEventListener('components-reconnect-state-changed', event => show(event.detail.state));
    async function connect(resume) {
        if (busy) return;
        busy = true;
        buttons.forEach(button => button.disabled = true);
        show('show');
        try {
            const restored = await (resume && typeof Blazor.resumeCircuit === 'function' ? Blazor.resumeCircuit() : Blazor.reconnect());
            show(restored ? 'hide' : 'rejected');
        } catch {
            show(resume ? 'resume-failed' : 'failed');
        } finally {
            busy = false;
            buttons.forEach(button => button.disabled = false);
        }
    }
    document.getElementById('reconnect-retry').addEventListener('click', () => connect(false));
    document.getElementById('reconnect-resume').addEventListener('click', () => connect(true));
    document.getElementById('reconnect-reload').addEventListener('click', () => location.reload());
    // Automatic attempts may have ended while the tab was asleep. Retry once on
    // returning to it; a rejected/expired circuit still requires explicit reload.
    document.addEventListener('visibilitychange', () => {
        if (document.visibilityState === 'visible' && currentState === 'failed') void connect(false);
    });
    // Existing circuits can stay connected during recovery. Move them to the independent HTML page.
    let maintenanceCheck = false;
    setInterval(async () => {
        if (maintenanceCheck) return;
        maintenanceCheck = true;
        const controller = new AbortController();
        const timeout = setTimeout(() => controller.abort(), 3000);
        try {
            const response = await fetch('/service-status', {cache:'no-store', signal:controller.signal});
            if (response.ok && (await response.json()).maintenance) location.reload();
        } catch { /* Keep the existing reconnect behavior on network errors. */ }
        finally { clearTimeout(timeout); maintenanceCheck = false; }
    }, 5000);
})();
