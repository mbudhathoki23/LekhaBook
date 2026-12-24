import assert from 'node:assert/strict';
import { test } from 'node:test';
import { browserModule } from './browserModule.mjs';

const { attach, detach } = await browserModule('RudhraLekha.UI/wwwroot/js/enterNav.js');

// Run the deferred caret callback after the first input event, as can happen on a busy UI thread.
function amountField(t, initial) {
    const callbacks = [];
    t.mock.method(globalThis, 'setTimeout', action => callbacks.push(action));
    globalThis.HTMLInputElement = class {
        inputMode = 'decimal';
        value = initial;
        selected = false;
        select() { this.selected = true; }
        type(digit) {
            this.value = (this.selected ? '' : this.value) + digit;
            this.selected = false;
        }
    };
    const input = new HTMLInputElement();
    globalThis.document = { activeElement: input };
    const handlers = new Map();
    const root = {
        querySelectorAll: () => [],
        addEventListener: (key, handler) => handlers.set(key, handler),
        removeEventListener: key => handlers.delete(key)
    };

    attach(root, false);
    t.after(() => {
        detach(root);
        delete globalThis.document;
        delete globalThis.HTMLInputElement;
    });
    handlers.get('focusin')({ currentTarget: root, target: input });
    return { input, root, flush: () => callbacks.splice(0).forEach(run => run()) };
}

test('a delayed focus handler cannot erase the first digit of a new amount', t => {
    const { input, flush } = amountField(t, '');
    input.type('1');
    flush();
    input.type('24.75');
    assert.equal(input.value, '124.75');
});

test('typing before the caret settles does not reselect an edited balance', t => {
    const { input, flush } = amountField(t, '12');
    input.value = '124';
    flush();
    input.type('.75');
    assert.equal(input.value, '124.75');
});

test('an unchanged existing amount is still selected for replacement', t => {
    const { input, flush } = amountField(t, '500');
    flush();
    input.type('60');
    assert.equal(input.value, '60');
});

for (const action of ['blur', 'detach']) {
    test('a pending selection is ignored after ' + action, t => {
        const { input, root, flush } = amountField(t, '500');
        if (action === 'blur') document.activeElement = null;
        else detach(root);
        flush();
        assert.equal(input.selected, false);
    });
}

/** A form with two lines of two fields, a save field after them, and an "add line" button. */
function linesForm(t, values) {
    const watchers = [];
    const saved = { HTMLElement: globalThis.HTMLElement, HTMLInputElement: globalThis.HTMLInputElement, document: globalThis.document,
        getComputedStyle: globalThis.getComputedStyle };
    globalThis.getComputedStyle = () => ({ visibility: 'visible' });
    globalThis.MutationObserver = class {
        constructor(run) { this.run = run; }
        observe() { watchers.push(this); }
        disconnect() { watchers.splice(watchers.indexOf(this), 1); }
    };
    globalThis.HTMLElement = class {
        tagName = 'INPUT'; type = 'text'; name = ''; disabled = false; readOnly = false; value = ''; isContentEditable = false;
        constructor(row) { this.row = row; }
        closest(selector) { return selector === '[data-enter-lines]' && this.row ? list : null; }
        matches() { return false; }
        getAttribute() { return null; }
        setAttribute() { }
        removeAttribute() { }
        hasAttribute() { return false; }
        getClientRects() { return [1]; }
        checkVisibility() { return true; }
        get offsetParent() { return root; }
        focus() { document.activeElement = this; }
        blur() { document.activeElement = null; }
        scrollIntoView() { }
        select() { }
    };
    globalThis.HTMLInputElement = globalThis.HTMLElement;
    const line = value => {
        const row = { contains: f => row.fields.includes(f) };
        row.fields = [new HTMLElement(row), new HTMLElement(row)];
        row.fields[0].value = value;
        return row;
    };
    const rows = values.map(line);
    const after = new HTMLElement(null);
    let added = 0;
    const add = new HTMLElement(null);
    add.click = () => { added++; rows.push(line('')); [...watchers].forEach(w => w.run()); };
    const list = { querySelectorAll: () => rows, contains: f => rows.some(r => r.contains(f)) };
    const handlers = new Map();
    const root = {
        querySelectorAll: selector => selector === '[data-enter-line]' ? rows : [...rows.flatMap(r => r.fields), after],
        querySelector: selector => selector === '[data-enter-add]' ? add : null,
        contains: () => true,
        addEventListener: (key, handler) => handlers.set(key, handler),
        removeEventListener: key => handlers.delete(key)
    };
    globalThis.document = { activeElement: null, querySelector: () => null };
    attach(root, false);
    t.after(() => {
        detach(root);
        delete globalThis.MutationObserver;
        for (const [key, value] of Object.entries(saved)) {
            if (value === undefined) delete globalThis[key]; else globalThis[key] = value;
        }
    });
    const enter = field => {
        document.activeElement = field;
        handlers.get('keydown')({ key: 'Enter', target: field, currentTarget: root, preventDefault() { }, stopPropagation() { } });
        return document.activeElement;
    };
    return { rows, after, enter, added: () => added };
}

test('Enter on the last field of the last line adds a line and moves to it', t => {
    t.mock.timers.enable({ apis: ['setTimeout'] });
    const form = linesForm(t, ['Rice']);
    const focused = form.enter(form.rows[0].fields[1]);
    assert.equal(form.added(), 1);
    assert.equal(focused, form.rows[1].fields[0]);
});

test('Enter on an empty last line leaves the lines', t => {
    t.mock.timers.enable({ apis: ['setTimeout'] });
    const form = linesForm(t, ['Rice', '']);
    assert.equal(form.enter(form.rows[1].fields[0]), form.after);
    assert.equal(form.added(), 0);
});

test('Enter inside an earlier line only moves on', t => {
    t.mock.timers.enable({ apis: ['setTimeout'] });
    const form = linesForm(t, ['Rice', 'Dal']);
    assert.equal(form.enter(form.rows[0].fields[1]), form.rows[1].fields[0]);
    assert.equal(form.added(), 0);
});
