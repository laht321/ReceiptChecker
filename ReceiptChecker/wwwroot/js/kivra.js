(() => {
    const root = document.querySelector('[data-kivra-login]');
    if (!root) return;
    const form = root.querySelector('[data-kivra-form]');
    const start = root.querySelector('[data-kivra-start]');
    const cancel = root.querySelector('[data-kivra-cancel]');
    const pending = root.querySelector('[data-kivra-pending]');
    const qr = root.querySelector('[data-kivra-qr]');
    const link = root.querySelector('[data-kivra-bankid]');
    const status = root.querySelector('[data-kivra-status]');
    const authenticated = root.querySelector('[data-kivra-authenticated]');
    const preview = root.querySelector('[data-kivra-preview]');
    const end = root.querySelector('[data-kivra-end]');
    const previewStatus = root.querySelector('[data-kivra-preview-status]');
    const list = root.querySelector('[data-kivra-list]');
    const more = root.querySelector('[data-kivra-more]');
    let nextOffset = null;
    let timer;
    let active = false;
    let polling = false;
    let generation = 0;

    async function post(url, offset) {
        const body = new FormData(form);
        if (offset !== undefined) body.set('offset', offset);
        const response = await fetch(url, { method: 'POST', body, cache: 'no-store' });
        const data = await response.json();
        if (!response.ok) throw new Error(data.error || 'Något gick fel. Försök igen.');
        return data;
    }

    function update(data) {
        if (data.state === 'pending') {
            active = true;
            start.hidden = true;
            pending.hidden = false;
            qr.src = data.qrImage;
            link.hidden = !data.bankIdUrl;
            if (data.bankIdUrl) link.href = data.bankIdUrl;
            status.textContent = 'Väntar på godkännande i BankID…';
            timer = setTimeout(poll, 1500);
            return;
        }
        active = false;
        start.hidden = data.state === 'complete';
        pending.hidden = true;
        authenticated.hidden = data.state !== 'complete';
        if (data.state !== 'complete') {
            list.replaceChildren();
            previewStatus.textContent = '';
            nextOffset = null;
            more.hidden = true;
        }
        qr.removeAttribute('src');
        link.removeAttribute('href');
        status.textContent = data.state === 'complete'
            ? 'Inloggningen lyckades. Välj om du vill hämta kvittolistan.'
            : data.state === 'failed' ? 'Inloggningen avbröts eller misslyckades. Försök igen.'
            : data.state === 'cancelled' ? 'Inloggningen har avbrutits.'
            : 'Inloggningen har gått ut. Starta ett nytt försök.';
    }

    async function poll() {
        if (polling) return;
        polling = true;
        const current = generation;
        try {
            const data = await post(root.dataset.poll);
            if (current === generation) update(data);
        } catch (error) {
            if (current !== generation) return;
            active = false;
            start.hidden = false;
            pending.hidden = true;
            status.textContent = error.message || 'Inloggningen kunde inte kontrolleras.';
        } finally {
            polling = false;
        }
    }

    start.addEventListener('click', async () => {
        start.disabled = true;
        status.textContent = 'Startar inloggningen…';
        generation++;
        try { update(await post(root.dataset.start)); }
        catch (error) { status.textContent = error.message || 'Inloggningen kunde inte startas.'; }
        finally { start.disabled = false; }
    });
    async function signOut(button) {
        generation++;
        clearTimeout(timer);
        button.disabled = true;
        preview.disabled = true;
        try { update(await post(root.dataset.cancel)); }
        catch (error) { status.textContent = error.message || 'Inloggningen kunde inte avbrytas.'; }
        finally { button.disabled = false; preview.disabled = false; }
    }
    cancel.addEventListener('click', () => signOut(cancel));
    end.addEventListener('click', () => signOut(end));
    async function loadPreview(offset) {
        const current = generation;
        preview.disabled = true;
        more.disabled = true;
        end.disabled = true;
        previewStatus.textContent = 'Hämtar kvittolistan…';
        try {
            const data = await post(root.dataset.preview, offset);
            if (current !== generation) return;
            if (offset === 0) list.replaceChildren();
            for (const receipt of data.receipts) {
                const row = document.createElement('li');
                row.textContent = `${receipt.store} · ${receipt.purchaseDate || 'datum saknas'} · ${receipt.amount || 'belopp saknas'}`;
                list.append(row);
            }
            nextOffset = data.nextOffset;
            more.hidden = nextOffset === null;
            const remaining = data.truncated ? (nextOffset === null ? 'Säkerhetsgränsen för förhandsvisning har nåtts; fler kvitton kan finnas. ' : 'Fler kvitton finns i Kivra. ') : '';
            previewStatus.textContent = `${list.childElementCount} ICA-kvitton visas. ${remaining}Ingenting har importerats.`;
        } catch (error) {
            if (current === generation) previewStatus.textContent = error.message || 'Kvittona kunde inte hämtas.';
        } finally { preview.disabled = false; more.disabled = false; end.disabled = false; }
    }
    preview.addEventListener('click', () => loadPreview(0));
    more.addEventListener('click', () => { if (nextOffset !== null) loadPreview(nextOffset); });
    document.addEventListener('visibilitychange', () => {
        if (!document.hidden && active) {
            clearTimeout(timer);
            poll();
        }
    });
    start.disabled = true;
    post(root.dataset.poll).then(data => { if (data.state !== 'expired') update(data); }).catch(() => {
        status.textContent = 'Kunde inte kontrollera en tidigare inloggning. Försök igen.';
    }).finally(() => { start.disabled = false; });
})();
