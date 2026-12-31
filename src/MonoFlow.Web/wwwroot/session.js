// A visible tab checks its login once a minute. Only recent user input or an
// actual server-side Agent run renews it; page polling alone is not activity.
window.monoSession = (() => {
    const bindings = new WeakMap();
    function expired(host) {
        const binding = bindings.get(host);
        if (binding) { binding.ended = true; clearInterval(binding.timer); }
        const dialog = host.querySelector('dialog');
        if (dialog && !dialog.open) dialog.showModal();
    }
    function stop(host) { bindings.get(host)?.dispose(); bindings.delete(host); }
    function start(host) {
        stop(host);
        const dialog = host.querySelector('dialog');
        const preventClose = event => event.preventDefault();
        dialog.addEventListener('cancel', preventClose);
        let lastActivity = Date.now(), checking = false, request;
        const binding = { ended:false, timer:null, dispose:null };
        const activity = event => { if (event.isTrusted) lastActivity = Date.now(); };
        const events = ['pointerdown', 'keydown', 'scroll'];
        events.forEach(name => document.addEventListener(name, activity, {passive:true, capture:true}));
        async function check() {
            if (binding.ended || checking || document.visibilityState !== 'visible') return;
            const token = host.querySelector('input[name="__RequestVerificationToken"]');
            if (!token || !host.dataset.sessionId) return;
            checking = true; request = new AbortController();
            const timeout = setTimeout(() => request?.abort(), 10000);
            try {
                const body = new URLSearchParams({__RequestVerificationToken:token.value, sessionId:host.dataset.sessionId, active:String(Date.now()-lastActivity < 300000)});
                const response = await fetch('/auth/session', {method:'POST', body, credentials:'same-origin', cache:'no-store', redirect:'error', signal:request.signal});
                if (response.status === 401) expired(host);
                // 403, maintenance and transport errors are not login-expiry signals.
            } catch { /* Retry on the next check; do not discard drafts on a transient failure. */ }
            finally { clearTimeout(timeout); checking=false; request=null; }
        }
        const visibility = () => { if (document.visibilityState === 'visible') void check(); };
        document.addEventListener('visibilitychange', visibility);
        binding.timer=setInterval(check, 60000);
        binding.dispose=()=>{binding.ended=true;clearInterval(binding.timer);request?.abort();events.forEach(name=>document.removeEventListener(name,activity,true));document.removeEventListener('visibilitychange',visibility);dialog.removeEventListener('cancel',preventClose);};
        bindings.set(host,binding);void check();
    }
    return {start,stop,expired};
})();
