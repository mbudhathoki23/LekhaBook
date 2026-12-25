// Swipe a list row towards its start to reveal its actions (AGENT_PLAN § 8.2, touch mode).
// Runs the same in the browser and inside the MAUI BlazorWebView.
//
// - Touch and pen only; a mouse keeps plain clicks and text selection.
// - Rows are marked [data-swipe-row], the part that moves [data-swipe-content], the buttons [data-swipe-actions].
// - The drag needs distance, or some distance plus speed; otherwise the row springs back.
// - A vertical drag stays a scroll: CSS touch-action lets the browser take it and cancel the pointer.
// - One row is open at a time. Tapping anywhere else, or on the open row, closes it.
// - Hidden actions are inert, so keyboards and screen readers never land on them. Opening the row's
//   link offers the same actions without a gesture.

const AXIS_LOCK_PX = 10;
const OPEN_FRACTION = 0.4;
const FLICK_MIN_PX = 24;
const FLICK_PX_PER_MS = 0.4;
const FLICK_WINDOW_MS = 100;
const OVERSHOOT = 0.15;
const CLICK_AFTER_SWIPE_MS = 400;

const attached = new WeakMap();

/** Whether the row should rest open, given how far (px) and how fast (px/ms) it was moving towards open. */
export function settlesOpen(offset, velocity, width) {
    if (offset >= FLICK_MIN_PX && Math.abs(velocity) >= FLICK_PX_PER_MS) {
        return velocity > 0;
    }
    return offset >= width * OPEN_FRACTION;
}

/** Follows the finger up to the width of the actions, then resists. */
export function dampen(offset, width) {
    if (offset <= 0) {
        return 0;
    }
    return offset <= width ? offset : width + (offset - width) * OVERSHOOT;
}

export function attach(root) {
    if (!root || attached.has(root)) {
        return;
    }

    let openRow = null;
    let drag = null;
    let swallowClickUntil = 0;

    const parts = row => ({
        content: row.querySelector('[data-swipe-content]'),
        actions: row.querySelector('[data-swipe-actions]'),
    });

    const move = (row, content, offset) => {
        content.style.transform = offset ? `translateX(${-offset * row.swipeSign}px)` : '';
    };

    const settle = (row, open) => {
        const { content, actions } = parts(row);
        row.removeAttribute('data-swipe-dragging');
        row.toggleAttribute('data-swipe-open', open);
        if (content) {
            move(row, content, open && actions ? actions.offsetWidth : 0);
        }
        if (actions) {
            actions.inert = !open;
        }
        if (open) {
            openRow = row;
        } else if (openRow === row) {
            openRow = null;
        }
    };

    const close = () => {
        if (openRow) {
            settle(openRow, false);
        }
    };

    const onDown = e => {
        swallowClickUntil = 0;
        if (drag || !e.isPrimary || e.pointerType === 'mouse') {
            return;
        }
        const row = e.target.closest('[data-swipe-row]');
        if (!row || e.target.closest('[data-swipe-actions]')) {
            return;
        }
        const { content, actions } = parts(row);
        if (!content || !actions) {
            return;
        }
        row.swipeSign = getComputedStyle(row).direction === 'rtl' ? -1 : 1;
        drag = {
            id: e.pointerId, row, content, x: e.clientX, y: e.clientY, active: false,
            width: actions.offsetWidth, start: row === openRow ? actions.offsetWidth : 0,
            offset: 0, samples: [{ t: e.timeStamp, dx: 0 }],
        };
    };

    const onMove = e => {
        if (!drag || e.pointerId !== drag.id) {
            return;
        }
        const dx = (drag.x - e.clientX) * drag.row.swipeSign;
        const dy = e.clientY - drag.y;
        if (!drag.active) {
            if (Math.abs(dy) > AXIS_LOCK_PX && Math.abs(dy) >= Math.abs(dx)) {
                drag = null;
                return;
            }
            if (Math.abs(dx) <= AXIS_LOCK_PX || Math.abs(dx) <= Math.abs(dy)) {
                return;
            }
            drag.active = true;
            if (openRow !== drag.row) {
                close();
            }
            drag.row.setAttribute('data-swipe-dragging', '');
            root.setPointerCapture?.(e.pointerId);
        }
        drag.offset = drag.start + dx;
        drag.samples = [...drag.samples.filter(s => e.timeStamp - s.t <= FLICK_WINDOW_MS), { t: e.timeStamp, dx }];
        move(drag.row, drag.content, dampen(drag.offset, drag.width));
    };

    // Without this the browser coasts on after a fast swipe and swallows a tap on the actions for about a second.
    const onTouchMove = e => {
        if (drag?.active && e.cancelable) {
            e.preventDefault();
        }
    };

    const onUp = e => {
        if (!drag || e.pointerId !== drag.id) {
            return;
        }
        const { row, active, offset, width, samples } = drag;
        drag = null;
        if (!active) {
            return;
        }
        swallowClickUntil = e.timeStamp + CLICK_AFTER_SWIPE_MS; // the browser may still click for the lifted finger
        const recent = samples.filter(s => e.timeStamp - s.t <= FLICK_WINDOW_MS);
        const [first, last] = [recent[0], recent.at(-1)];
        const velocity = first && last.t > first.t ? (last.dx - first.dx) / (last.t - first.t) : 0;
        settle(row, settlesOpen(offset, velocity, width));
    };

    const onCancel = e => {
        if (!drag || e.pointerId !== drag.id) {
            return;
        }
        const { row, active, start } = drag;
        drag = null;
        if (active) {
            settle(row, start > 0);
        }
    };

    // Capture phase, so a tap that only closes a row never reaches its link.
    const onClick = e => {
        const afterSwipe = e.timeStamp < swallowClickUntil;
        swallowClickUntil = 0;
        if (!afterSwipe && e.target.closest('[data-swipe-actions]')) {
            close();
            return;
        }
        const onOpenRow = openRow?.contains(e.target);
        if (!afterSwipe && !onOpenRow) {
            return;
        }
        e.preventDefault();
        e.stopPropagation();
        if (!afterSwipe) {
            close();
        }
    };

    const onOutsideDown = e => {
        if (openRow && !openRow.contains(e.target)) {
            close();
        }
    };

    root.addEventListener('pointerdown', onDown);
    root.addEventListener('pointermove', onMove);
    root.addEventListener('touchmove', onTouchMove, { passive: false });
    root.addEventListener('pointerup', onUp);
    root.addEventListener('pointercancel', onCancel);
    root.addEventListener('click', onClick, true);
    document.addEventListener('pointerdown', onOutsideDown, true);

    attached.set(root, () => {
        root.removeEventListener('pointerdown', onDown);
        root.removeEventListener('pointermove', onMove);
        root.removeEventListener('touchmove', onTouchMove);
        root.removeEventListener('pointerup', onUp);
        root.removeEventListener('pointercancel', onCancel);
        root.removeEventListener('click', onClick, true);
        document.removeEventListener('pointerdown', onOutsideDown, true);
    });
}

export function detach(root) {
    attached.get(root)?.();
    attached.delete(root);
}
