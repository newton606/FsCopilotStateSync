class Bus extends Emitter {
    constructor() {
        super();

        this._maxRawBytes = 480;
        this._maxChunkChars = 340;
        this._chunkSeq = 0;
        this._partials = new Map();

        this.CommBusListener = RegisterCommBusListener(() => {
            console.log("[FsCopilot] [Bus] Register");
        });
        this.CommBusListener.on("FSC_CLIENT_EVENT", (dataStr) => {
            console.log(`[FsCopilot] [Bus] (recv) ${dataStr}`);
            let data;
            try {
                data = JSON.parse(dataStr);
            } catch (e) {
                console.error('[FsCopilot] [Bus] (recv) Invalid JSON', e);
                return;
            }

            if (data && data.type === 'chunk') {
                const reassembled = this._receiveChunk(data);
                if (!reassembled) return;
                try {
                    data = JSON.parse(reassembled);
                } catch (e) {
                    console.error('[FsCopilot] [Bus] (recv) Invalid reassembled JSON', e);
                    return;
                }
            }

            this.dispatchEvent('message', data);
        });
    }

    send(data) {
        const msg = JSON.stringify(data);
        if (msg.length <= this._maxRawBytes) {
            this.CommBusListener.callWasm("FSC_GAUGE_EVENT", msg);
            console.log(`[FsCopilot] [Bus] (send) ${msg}`);
            return;
        }

        const id = `js${++this._chunkSeq}_${Math.floor(Math.random() * 10000)}`;
        const slices = [];
        let offset = 0;
        while (offset < msg.length) {
            let len = Math.min(this._maxChunkChars, msg.length - offset);
            while (len > 1) {
                const candidate = JSON.stringify({ type: 'chunk', id, i: slices.length, n: 999, d: msg.substring(offset, offset + len) });
                if (candidate.length <= this._maxRawBytes) break;
                len = Math.max(1, Math.floor(len * 3 / 4));
            }
            slices.push(msg.substring(offset, offset + len));
            offset += len;
        }

        const total = slices.length;
        for (let i = 0; i < total; i++) {
            const frame = JSON.stringify({ type: 'chunk', id, i, n: total, d: slices[i] });
            this.CommBusListener.callWasm("FSC_GAUGE_EVENT", frame);
        }
        console.log(`[FsCopilot] [Bus] (send chunked ${total} frames, ${msg.length} chars)`);
    }

    _receiveChunk(pkt) {
        const now = Date.now();
        for (const [k, v] of this._partials.entries()) {
            if (now - v.updatedAt > 5000) this._partials.delete(k);
        }

        const { id, i, n, d } = pkt;
        if (!id || typeof i !== 'number' || typeof n !== 'number' || n <= 0 || n > 256 || i < 0 || i >= n || typeof d !== 'string') {
            return null;
        }

        let entry = this._partials.get(id);
        if (!entry || entry.parts.length !== n) {
            entry = { parts: new Array(n).fill(null), received: 0, updatedAt: now };
            this._partials.set(id, entry);
        }

        if (entry.parts[i] === null) entry.received++;
        entry.parts[i] = d;
        entry.updatedAt = now;

        if (entry.received < n) return null;
        this._partials.delete(id);
        return entry.parts.join('');
    }
}
