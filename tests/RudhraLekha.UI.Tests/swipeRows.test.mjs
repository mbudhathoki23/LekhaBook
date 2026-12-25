import assert from 'node:assert/strict';
import { test } from 'node:test';
import { browserModule } from './browserModule.mjs';

const { attach, detach, settlesOpen, dampen } = await browserModule('RudhraLekha.UI/wwwroot/js/swipeRows.js');

const WIDTH = 200;

function listeners() {
    const handlers = new Map();
    return {
        handlers,
        addEventListener: (key, handler) => handlers.set(key, handler),
        removeEventListener: key => handlers.delete(key),
    };
}

/** One row with its content and actions, plus just enough DOM for the module. */
function rowOf() {
    const attributes = new Set();
    const actions = { offsetWidth: WIDTH, inert: true };
    const content = { style: { transform: '' } };
    const row = {
        querySelector: s => (s === '[data-swipe-content]' ? content : actions),
        setAttribute: name => attributes.add(name),
        removeAttribute: name => attributes.delete(name),
        toggleAttribute: (name, on) => (on ? attributes.add(name) : attributes.delete(name)),
        contains: target => target.row === row,
    };
    const part = inActions => ({ row, closest: s => (s === '[data-swipe-row]' ? row : inActions ? actions : null) });
    return { actions, content, onContent: part(false), onAction: part(true), isOpen: () => attributes.has('data-swipe-open') };
}

function list(t, direction = 'ltr') {
    const root = listeners();
    globalThis.document = listeners();
    globalThis.getComputedStyle = () => ({ direction });
    attach(root);
    t.after(() => {
        detach(root);
        delete globalThis.document;
        delete globalThis.getComputedStyle;
    });

    let time = 0;
    const fire = (type, target, x = 0, y = 0, extra = {}) => {
        const e = {
            type, target, clientX: x, clientY: y, timeStamp: time, pointerId: 1, isPrimary: true, pointerType: 'touch',
            prevented: false, stopped: false,
            preventDefault() { this.prevented = true; },
            stopPropagation() { this.stopped = true; },
            ...extra,
        };
        if (type === 'pointerdown') document.handlers.get(type)?.(e);
        root.handlers.get(type)?.(e);
        return e;
    };
    /** Drags in 10 slow steps, so distance alone decides. */
    const swipe = (row, dx, dy = 0, extra = {}, end = 'pointerup') => {
        fire('pointerdown', row.onContent, 300, 300, extra);
        for (let i = 1; i <= 10; i++) {
            time += 100;
            fire('pointermove', row.onContent, 300 + (dx * i) / 10, 300 + (dy * i) / 10, extra);
        }
        time += 150;
        fire(end, row.onContent, 300 + dx, 300 + dy, extra);
    };
    return { root, fire, swipe, wait: ms => { time += ms; } };
}

test('a row opens on distance, or on a flick in that direction', () => {
    assert.equal(settlesOpen(79, 0, WIDTH), false);
    assert.equal(settlesOpen(80, 0, WIDTH), true);
    assert.equal(settlesOpen(30, 0.5, WIDTH), true);
    assert.equal(settlesOpen(20, 2, WIDTH), false, 'speed alone is not intent');
    assert.equal(settlesOpen(150, -0.5, WIDTH), false, 'flicked back');
});

test('the row follows the finger, then resists past its actions', () => {
    assert.equal(dampen(-50, WIDTH), 0);
    assert.equal(dampen(120, WIDTH), 120);
    assert.equal(dampen(300, WIDTH), 215);
});

test('swiping left reveals the actions and makes them reachable', t => {
    const row = rowOf();
    list(t).swipe(row, -120);
    assert.equal(row.isOpen(), true);
    assert.equal(row.actions.inert, false);
    assert.equal(row.content.style.transform, 'translateX(-200px)');
});

test('a short swipe springs back', t => {
    const row = rowOf();
    list(t).swipe(row, -50);
    assert.equal(row.isOpen(), false);
    assert.equal(row.actions.inert, true);
    assert.equal(row.content.style.transform, '');
});

test('a quick flick opens even when the browser reports a single move', t => {
    const row = rowOf();
    const { fire, wait } = list(t);
    fire('pointerdown', row.onContent, 300);
    wait(40);
    fire('pointermove', row.onContent, 250);
    wait(8);
    fire('pointerup', row.onContent, 250);
    assert.equal(row.isOpen(), true);
});

test('right-to-left rows open the other way', t => {
    const row = rowOf();
    const { swipe } = list(t, 'rtl');
    swipe(row, -120);
    assert.equal(row.isOpen(), false);
    swipe(row, 120);
    assert.equal(row.content.style.transform, 'translateX(200px)');
});

test('scrolling, a mouse drag and a cancelled drag open nothing', t => {
    const row = rowOf();
    const { swipe } = list(t);
    swipe(row, -120, 200);
    swipe(row, -120, 0, { pointerType: 'mouse' });
    swipe(row, -120, 0, {}, 'pointercancel');
    assert.equal(row.isOpen(), false);
    assert.equal(row.content.style.transform, '');
});

test('the browser is kept from flinging while a row is dragged, but not from scrolling', t => {
    const row = rowOf();
    const { fire } = list(t);
    fire('pointerdown', row.onContent, 300, 300);
    fire('pointermove', row.onContent, 300, 340);
    assert.equal(fire('touchmove', row.onContent, 0, 0, { cancelable: true }).prevented, false);
    fire('pointerup', row.onContent, 300, 340);

    fire('pointerdown', row.onContent, 300, 300);
    fire('pointermove', row.onContent, 260, 300);
    assert.equal(fire('touchmove', row.onContent, 0, 0, { cancelable: true }).prevented, true);
});

test('the click after a swipe does not follow the link and leaves the row open', t => {
    const row = rowOf();
    const { swipe, fire } = list(t);
    swipe(row, -120);
    assert.equal(fire('click', row.onContent).prevented, true);
    assert.equal(row.isOpen(), true);
});

test('tapping an open row closes it; the next tap follows the link', t => {
    const row = rowOf();
    const { swipe, fire, wait } = list(t);
    swipe(row, -120);
    wait(1000);
    fire('pointerdown', row.onContent);
    const tap = fire('click', row.onContent);
    assert.deepEqual([tap.prevented, tap.stopped, row.isOpen()], [true, true, false]);
    assert.equal(fire('click', row.onContent).prevented, false);
});

test('an action click goes through and closes the row', t => {
    const row = rowOf();
    const { swipe, fire, wait } = list(t);
    swipe(row, -120);
    wait(1000);
    fire('pointerdown', row.onAction);
    assert.equal(row.isOpen(), true);
    assert.equal(fire('click', row.onAction).prevented, false);
    assert.equal(row.isOpen(), false);
});

test('opening one row closes the other', t => {
    const [first, second] = [rowOf(), rowOf()];
    const { swipe } = list(t);
    swipe(first, -120);
    swipe(second, -120);
    assert.deepEqual([first.isOpen(), second.isOpen()], [false, true]);
});

test('detach removes every listener', t => {
    const { root } = list(t);
    assert.ok(root.handlers.size > 0);
    detach(root);
    assert.equal(root.handlers.size + document.handlers.size, 0);
});
