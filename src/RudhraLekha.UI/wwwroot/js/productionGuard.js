// Blocks right-click context menus and browser developer-tool shortcuts in published builds.
// On menu navigation links marked with [data-nav-context-menu="true"], shows a custom context
// menu with only "Open in new tab" (never exposing browser Inspect / DevTools options).
let installed = false;
let menuEl = null;
let menuButton = null;
let menuLabel = null;
let currentHref = null;

function hideMenu() {
    currentHref = null;
    if (menuEl) {
        menuEl.hidden = true;
    }
}

function ensureMenu() {
    if (menuEl) {
        return menuEl;
    }

    const menu = document.createElement('div');
    menu.className = 'lb-nav-context-menu';
    menu.setAttribute('role', 'menu');
    menu.hidden = true;

    const btn = document.createElement('button');
    btn.type = 'button';
    btn.className = 'lb-nav-context-menu-item';
    btn.setAttribute('role', 'menuitem');

    const icon = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
    icon.setAttribute('viewBox', '0 0 24 24');
    icon.setAttribute('width', '18');
    icon.setAttribute('height', '18');
    icon.setAttribute('aria-hidden', 'true');
    icon.classList.add('lb-nav-context-menu-icon');

    const path = document.createElementNS('http://www.w3.org/2000/svg', 'path');
    path.setAttribute('fill', 'currentColor');
    path.setAttribute('d', 'M19 19H5V5h7V3H5a2 2 0 0 0-2 2v14a2 2 0 0 0 2 2h14a2 2 0 0 0 2-2v-7h-2v7zM14 3v2h3.59l-9.83 9.83 1.41 1.41L19 6.41V10h2V3h-7z');
    icon.appendChild(path);

    const label = document.createElement('span');
    btn.appendChild(icon);
    btn.appendChild(label);

    btn.addEventListener('click', () => {
        const href = currentHref;
        hideMenu();
        if (href) {
            window.open(href, '_blank', 'noopener');
        }
    });

    menu.appendChild(btn);
    document.body.appendChild(menu);

    menuEl = menu;
    menuButton = btn;
    menuLabel = label;
    return menu;
}

function safeHttpHref(link) {
    if (!link || !link.href) {
        return null;
    }
    try {
        const url = new URL(link.href, window.location.href);
        if (url.protocol === 'http:' || url.protocol === 'https:') {
            return url.href;
        }
    } catch {
        return null;
    }
    return null;
}

function showNavMenu(x, y, href, labelText) {
    const menu = ensureMenu();
    currentHref = href;
    menuLabel.textContent = labelText || 'Open in new tab';

    // Keep direction synced with current language (e.g. Arabic RTL).
    const dirHost = document.querySelector('[dir="rtl"], [dir="ltr"]');
    menu.dir = dirHost?.getAttribute('dir') || document.documentElement.dir || 'ltr';

    menu.hidden = false;
    menu.style.left = '0px';
    menu.style.top = '0px';

    const rect = menu.getBoundingClientRect();
    const pad = 8;
    const left = Math.max(pad, Math.min(x, window.innerWidth - rect.width - pad));
    const top = Math.max(pad, Math.min(y, window.innerHeight - rect.height - pad));
    menu.style.left = `${left}px`;
    menu.style.top = `${top}px`;

    menuButton.focus({ preventScroll: true });
}

function onContextMenu(e) {
    // Always block the native browser context menu (hides Inspect / View Source everywhere).
    e.preventDefault();

    const target = e.target instanceof Element ? e.target : null;
    const link = target?.closest('[data-nav-context-menu="true"] a[href]');
    if (!link) {
        hideMenu();
        return;
    }

    const href = safeHttpHref(link);
    if (!href) {
        hideMenu();
        return;
    }

    const container = link.closest('[data-nav-context-menu="true"]');
    const labelText = container?.getAttribute('data-open-new-tab-label') || 'Open in new tab';
    showNavMenu(e.clientX, e.clientY, href, labelText);
}

function onPointerDown(e) {
    if (menuEl && !menuEl.hidden && !(e.target instanceof Node && menuEl.contains(e.target))) {
        hideMenu();
    }
}

function onKeyDown(e) {
    const key = (e.key || '').toLowerCase();
    const ctrlOrMeta = e.ctrlKey || e.metaKey;

    if (e.key === 'Escape' && menuEl && !menuEl.hidden) {
        hideMenu();
        return;
    }

    // F12
    if (e.key === 'F12' || e.keyCode === 123) {
        e.preventDefault();
        e.stopPropagation();
        return;
    }

    // Ctrl+Shift+I / J / C / K / E (Windows/Linux) or Cmd+Option+I / J / C / K / E (macOS)
    if (ctrlOrMeta && (e.shiftKey || e.altKey) && (key === 'i' || key === 'j' || key === 'c' || key === 'k' || key === 'e')) {
        e.preventDefault();
        e.stopPropagation();
        return;
    }

    // Ctrl+U / Cmd+U / Cmd+Option+U (View Source)
    if (ctrlOrMeta && key === 'u') {
        e.preventDefault();
        e.stopPropagation();
    }
}

export function install() {
    if (installed || window.__lbProductionGuardInstalled) {
        return;
    }
    installed = true;
    window.__lbProductionGuardInstalled = true;
    document.addEventListener('contextmenu', onContextMenu, true);
    document.addEventListener('keydown', onKeyDown, true);
    document.addEventListener('pointerdown', onPointerDown, true);
    window.addEventListener('scroll', hideMenu, true);
    window.addEventListener('resize', hideMenu);
    window.addEventListener('blur', hideMenu);
}

install();
