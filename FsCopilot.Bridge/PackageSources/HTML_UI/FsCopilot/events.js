const nativeInputSetter = Object.getOwnPropertyDescriptor(window.HTMLInputElement.prototype, 'value').set;
const nativeTextAreaSetter = window.HTMLTextAreaElement
    ? Object.getOwnPropertyDescriptor(window.HTMLTextAreaElement.prototype, 'value').set
    : null;
const nativeSelectSetter = window.HTMLSelectElement
    ? Object.getOwnPropertyDescriptor(window.HTMLSelectElement.prototype, 'value').set
    : null;

class HtmlEvents extends Emitter {
    constructor() {
        super();

        this._id2El = new Map();
        this._el2Id = new Map();

        this._watched = {
            input: new WeakSet(),
            change: new WeakSet(),
            keypress: new WeakSet(),
            keydown: new WeakSet()
        };

        this._onMouse = (ev) => {
            if (ev.selfEmit || ev.button !== 0) return;

            let el = ev.target;
            while (el && !this._el2Id.get(el)) el = el.parentNode;
            if (!el) return;

            // Checkboxes/radios are synced by explicit state in _onChange rather than blind click replay
            if (el instanceof HTMLInputElement && (el.type === 'checkbox' || el.type === 'radio')) {
                return;
            }

            const id = this._el2Id.get(el);
            const context = this._computeContextSignature();
            // Capture post-click toggle/check state on next microtask so receivers can verify state before clicking
            const emitClick = () => {
                const expectedState = this._readElementState(el);
                this.dispatchEvent('emit', {
                    type: 'mouseup',
                    id,
                    context,
                    expectedState
                });
            };
            setTimeout(emitClick, 0);
        };

        this._onInput = (ev) => {
            if (ev.selfEmit) return;
            const el = ev.target;
            const id = this._el2Id.get(el);
            if (!id) return;
            this.dispatchEvent('emit', {
                type: 'input',
                id,
                value: el.value,
                context: this._computeContextSignature()
            });
        };

        this._onChange = (ev) => {
            if (ev.selfEmit) return;
            const el = ev.target;
            const id = this._el2Id.get(el);
            if (!id) return;

            if (el instanceof HTMLInputElement && (el.type === 'checkbox' || el.type === 'radio')) {
                this.dispatchEvent('emit', {
                    type: 'checked',
                    id,
                    value: el.checked ? '1' : '0',
                    context: this._computeContextSignature(),
                    expectedState: el.checked ? 'checked:1' : 'checked:0'
                });
                return;
            }

            if (el instanceof HTMLSelectElement) {
                this.dispatchEvent('emit', {
                    type: 'select',
                    id,
                    value: String(el.value),
                    context: this._computeContextSignature(),
                    expectedState: `val:${el.value}`
                });
            }
        };

        this._onKeypress = (ev) => {
            if (ev.selfEmit) return;
            this.dispatchEvent('emit', {
                type: 'keypress',
                id: this._el2Id.get(ev.target),
                value: String(ev.keyCode),
                context: this._computeContextSignature()
            });
        };

        this._onKeydown = (ev) => {
            if (ev.selfEmit) return;
            this.dispatchEvent('emit', {
                type: 'keydown',
                id: this._el2Id.get(ev.target),
                value: String(ev.keyCode),
                context: this._computeContextSignature()
            });
        };

        document.addEventListener('mouseup', this._onMouse, false);
        document.querySelectorAll('*').forEach(el => this._initElement(el));

        new MutationObserver(muts => {
            muts.forEach(m => m.addedNodes.forEach(n => {
                if (n.nodeType === 1) {
                    this._initElement(n);
                    n.querySelectorAll('*').forEach(el => this._initElement(el));
                }
            }));
        }).observe(document.documentElement, { childList: true, subtree: true });
    }

    /**
     * Replays a remote interaction or applies a verified element state into the DOM.
     * Performs pre-apply state checks for stateful elements (checkboxes, inputs, selects,
     * aria-checked/pressed toggles) so peers stay converged instead of inverting toggles.
     */
    dispatch(type, id, value, context, expectedState) {
        const el = this._id2El.get(id);
        if (!el) return;

        // Pre-apply state verification for stateful controls & toggles
        if (expectedState) {
            const currentState = this._readElementState(el);
            if (currentState && currentState === expectedState) {
                return; // Already in desired state -> skip blind replay!
            }
        }

        let evt;
        switch (type) {
            case 'mouseup':
                ['mousedown', 'mouseup', 'click'].forEach(evType => {
                    evt = new MouseEvent(evType, { bubbles: true, cancelable: true });
                    evt.selfEmit = true;
                    el.dispatchEvent(evt);
                });
                break;

            case 'checked': {
                if (!(el instanceof HTMLInputElement)) return;
                const desired = value === '1' || value === 'true';
                if (el.checked === desired) return; // Pre-apply check
                el.checked = desired;
                evt = new Event('change', { bubbles: true });
                evt.selfEmit = true;
                el.dispatchEvent(evt);
                break;
            }

            case 'select': {
                if (!(el instanceof HTMLSelectElement)) return;
                if (String(el.value) === String(value)) return; // Pre-apply check
                if (nativeSelectSetter) nativeSelectSetter.call(el, value);
                else el.value = value;
                evt = new Event('change', { bubbles: true });
                evt.selfEmit = true;
                el.dispatchEvent(evt);
                break;
            }

            case 'input': {
                if (String(el.value) === String(value)) return; // Pre-apply check
                if (el instanceof HTMLTextAreaElement && nativeTextAreaSetter) {
                    nativeTextAreaSetter.call(el, value);
                } else {
                    nativeInputSetter.call(el, value);
                }
                evt = new InputEvent('input', { bubbles: true, data: value });
                evt.selfEmit = true;
                el.dispatchEvent(evt);
                break;
            }

            case 'keypress':
                evt = new KeyboardEvent('keypress', { bubbles: true, keyCode: Number(value) });
                evt.selfEmit = true;
                el.dispatchEvent(evt);
                break;

            case 'keydown':
                evt = new KeyboardEvent('keydown', { bubbles: true, keyCode: Number(value) });
                evt.selfEmit = true;
                el.dispatchEvent(evt);
                break;
        }
    }

    /**
     * Collects a snapshot of current stateful DOM controls (checkboxes, selects, inputs)
     * so joining Slaves can converge HTML EFB / checklist state without replaying clicks.
     */
    captureStateSnapshot() {
        const items = [];
        for (const [id, el] of this._id2El.entries()) {
            if (!el.isConnected) continue;
            if (el instanceof HTMLInputElement) {
                if (el.type === 'checkbox' || el.type === 'radio') {
                    items.push({ id, type: 'checked', value: el.checked ? '1' : '0' });
                } else if (el.value) {
                    items.push({ id, type: 'input', value: String(el.value) });
                }
            } else if (el instanceof HTMLSelectElement) {
                items.push({ id, type: 'select', value: String(el.value) });
            }
        }
        return items;
    }

    applyStateSnapshot(items) {
        if (!Array.isArray(items)) return;
        for (const item of items) {
            if (!item || !item.id || !item.type) continue;
            this.dispatch(item.type, item.id, item.value);
        }
    }

    _readElementState(el) {
        if (el instanceof HTMLInputElement && (el.type === 'checkbox' || el.type === 'radio')) {
            return el.checked ? 'checked:1' : 'checked:0';
        }
        if (el instanceof HTMLSelectElement) {
            return `val:${el.value}`;
        }
        const ariaChecked = el.getAttribute('aria-checked');
        if (ariaChecked !== null) return `aria-checked:${ariaChecked}`;
        const ariaPressed = el.getAttribute('aria-pressed');
        if (ariaPressed !== null) return `aria-pressed:${ariaPressed}`;
        const ariaSelected = el.getAttribute('aria-selected');
        if (ariaSelected !== null) return `aria-selected:${ariaSelected}`;
        if (el.classList && (el.classList.contains('checked') || el.classList.contains('completed'))) {
            return 'cls:checked';
        }
        return null;
    }

    _computeContextSignature() {
        const parts = [];
        const activeTab = document.querySelector('[aria-selected="true"], .tab.active, .nav-item.active');
        if (activeTab && activeTab.textContent) {
            parts.push('tab:' + activeTab.textContent.trim().slice(0, 32));
        }
        const heading = document.querySelector('h1, h2, .page-title, .header-title');
        if (heading && heading.textContent) {
            parts.push('hdr:' + heading.textContent.trim().slice(0, 32));
        }
        return parts.length > 0 ? parts.join('|') : null;
    }

    _initElement(el) {
        if (!(el instanceof HTMLElement)) return;
        this._assignId(el);
        this._attachListeners(el);
    }

    _assignId(el) {
        if (this._el2Id.has(el)) return;

        // Prefer stable semantic identifiers before falling back to positional DOM path
        const semantic =
            (el.id && !el.id.startsWith('fsc_') ? `id:${el.id}` : null) ||
            (el.getAttribute('data-testid') ? `tid:${el.getAttribute('data-testid')}` : null) ||
            (el.getAttribute('data-id') ? `did:${el.getAttribute('data-id')}` : null) ||
            (el.getAttribute('data-key') ? `dkey:${el.getAttribute('data-key')}` : null) ||
            (el.getAttribute('name') ? `name:${el.tagName}:${el.getAttribute('name')}` : null);

        let keyStr = semantic;
        if (!keyStr) {
            const pathParts = [];
            let node = el;
            while (node && node.nodeType === 1) {
                let index = 0;
                let sib = node;
                while ((sib = sib.previousElementSibling)) index++;
                pathParts.push(node.tagName + ':' + index);
                node = node.parentElement;
            }
            pathParts.reverse();
            keyStr = pathParts.join('/');
        }

        let hash = 0;
        for (let i = 0; i < keyStr.length; i++) {
            hash = ((hash << 5) - hash) + keyStr.charCodeAt(i);
            hash |= 0;
        }

        let id = 'fsc_' + Math.abs(hash);
        while (this._id2El.has(id) && this._id2El.get(id) !== el) {
            id += '1';
        }

        this._el2Id.set(el, id);
        this._id2El.set(id, el);
    }

    _attachListeners(el) {
        const store = window.fscListeners;

        const has = (type) => {
            if (!store) return false;
            const set = store.get(el);
            return !!set && set.has(type);
        };

        const subscribe = (type, handler) => {
            const bucket = this._watched[type];
            if (!bucket || bucket.has(el)) return;
            bucket.add(el);
            el.addEventListener(type, handler, false);
        };

        if (el instanceof HTMLInputElement) {
            if (el.type === 'checkbox' || el.type === 'radio') {
                subscribe('change', this._onChange);
            } else {
                subscribe('input', this._onInput);
            }
            return;
        }

        if (el instanceof HTMLTextAreaElement) {
            subscribe('input', this._onInput);
            return;
        }

        if (el instanceof HTMLSelectElement) {
            subscribe('change', this._onChange);
            return;
        }

        if (has('keypress')) subscribe('keypress', this._onKeypress);
        if (has('keydown')) subscribe('keydown', this._onKeydown);
    }
}
