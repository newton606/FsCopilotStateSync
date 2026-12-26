class Hook {
    constructor(instrument) {
        const hookId = Math.floor(Math.random() * 100000);
        const id = instrument.instrumentIdentifier;
        SimVar.SetSimVarValue('L:FSC_HOOK', 'number', hookId);

        const bus = new Bus();

        const interact = instrument.onInteractionEvent;
        instrument.onInteractionEvent = (_args) => {
            interact.call(instrument, _args);
            if (SimVar.GetSimVarValue('L:FSC_HOOK', 'number') != hookId) return;
            bus.send({ type: 'hevent', name: _args[0] });
        };

        if (!instrument.isInteractive) return;

        const events = new HtmlEvents();
        events.addEventListener('emit', ev => bus.send({
            type: 'interact',
            instrument: id,
            event: ev.type,
            id: ev.id,
            value: ev.value ?? null,
            context: ev.context ?? null,
            expectedState: ev.expectedState ?? null
        }));

        bus.addEventListener('message', msg => {
            if (!msg) return;
            if (msg.type === 'interact') {
                if (id !== msg.instrument) return;
                events.dispatch(msg.event, msg.id, msg.value, msg.context, msg.expectedState);
                return;
            }
            if (msg.type === 'dom_snapshot_req') {
                const items = events.captureStateSnapshot();
                if (items.length > 0) {
                    bus.send({ type: 'dom_snapshot', instrument: id, items });
                }
                return;
            }
            if (msg.type === 'dom_snapshot') {
                if (id !== msg.instrument) return;
                events.applyStateSnapshot(msg.items);
            }
        });
    }
}
