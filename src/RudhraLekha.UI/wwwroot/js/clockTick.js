// Live clock for WelcomeClockBanner. Ticks in the browser so the server (Blazor circuit) is not
// woken up every second. Elements carry data-clock="h|m|s|ap"; the offset is the UTC offset in
// minutes of the time the server rendered, so both show the same time.

export function start(root, offsetMinutes) {
    const parts = {};
    root.querySelectorAll('[data-clock]').forEach(el => { parts[el.dataset.clock] = el; });

    let timer = 0;
    let stopped = false;

    const set = (el, text) => {
        // Edit the existing text node in place: Blazor holds a reference to it.
        const node = el?.firstChild;
        if (!node || node.data === text) {
            return;
        }
        node.data = text;
        el.style.animation = 'none';
        void el.offsetWidth; // restart the CSS digit animation
        el.style.animation = '';
    };

    const pad = n => (n < 10 ? '0' : '') + n;

    const tick = () => {
        if (stopped) {
            return;
        }
        const t = new Date(Date.now() + offsetMinutes * 60000);
        const h24 = t.getUTCHours();
        set(parts.h, pad(h24 % 12 === 0 ? 12 : h24 % 12));
        set(parts.m, pad(t.getUTCMinutes()));
        set(parts.s, pad(t.getUTCSeconds()));
        set(parts.ap, h24 < 12 ? 'AM' : 'PM');
        // Next tick on the next whole second; slow down while the tab is hidden.
        timer = setTimeout(tick, document.hidden ? 5000 : 1000 - (Date.now() % 1000) + 5);
    };

    const onVisible = () => {
        if (!document.hidden) {
            clearTimeout(timer);
            tick();
        }
    };

    document.addEventListener('visibilitychange', onVisible);
    tick();

    return {
        dispose() {
            stopped = true;
            clearTimeout(timer);
            document.removeEventListener('visibilitychange', onVisible);
        },
    };
}
