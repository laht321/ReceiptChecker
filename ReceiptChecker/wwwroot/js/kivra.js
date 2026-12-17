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
    const since = root.querySelector('[data-kivra-since]');
    const importButton = root.querySelector('[data-kivra-import]');
    const importStatus = root.querySelector('[data-kivra-import-status]');
    const failures = root.querySelector('[data-kivra-failures]');
    const done = root.querySelector('[data-kivra-done]');
    let nextOffset = null;
    let timer;
    let active = false;
    let polling = false;
    let generation = 0;

    async function post(url, offset, fields) {
        const body = new FormData(form);
        if (offset !== undefined) body.set('offset', offset);
        for (const [name, value] of Object.entries(fields || {})) body.set(name, value);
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
            importStatus.textContent = '';
            failures.replaceChildren();
            failures.hidden = true;
            done.hidden = true;
        }
        qr.removeAttribute('src');
        link.removeAttribute('href');
        status.textContent = data.state === 'complete'
            ? 'Inloggningen lyckades. Välj startdatum och importera kvittona.'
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
            previewStatus.textContent = `${list.childElementCount} ICA-kvitton visas. ${remaining}`.trim();
        } catch (error) {
            if (current === generation) previewStatus.textContent = error.message || 'Kvittona kunde inte hämtas.';
        } finally { preview.disabled = false; more.disabled = false; end.disabled = false; }
    }
    function setBusy(busy) {
        for (const button of [importButton, preview, more, end]) button.disabled = busy;
        since.disabled = busy;
    }
    importButton.addEventListener('click', async () => {
        if (!since.reportValidity()) return;
        const current = generation;
        setBusy(true);
        failures.replaceChildren();
        failures.hidden = true;
        done.hidden = true;
        let imported = 0;
        let alreadySaved = 0;
        let failed = 0;
        let unsupported = 0;
        let stalled = 0;
        importStatus.textContent = 'Hämtar kvitton från Kivra… Det kan ta en stund.';
        try {
            for (let round = 0; ; round++) {
                const data = await post(root.dataset.import, undefined, { since: since.value });
                if (current !== generation) return;
                imported += data.imported;
                // Senare omgångar räknar även kvitton från tidigare omgångar som redan sparade.
                if (round === 0) alreadySaved = data.alreadySaved;
                unsupported = data.unsupported;
                failed += data.failures.length;
                for (const failure of data.failures) {
                    const row = document.createElement('li');
                    row.textContent = `${failure.store} · ${failure.purchaseDate || 'datum saknas'}: ${failure.reason}`;
                    failures.append(row);
                }
                failures.hidden = failures.childElementCount === 0;
                if (data.remaining === 0) break;
                const progressed = data.imported > 0 || data.failures.length > 0;
                stalled = progressed ? 0 : stalled + 1;
                if (stalled >= (data.rateLimited ? 5 : 1)) throw new Error('Importen gick inte framåt. Försök igen om en stund.');
                if (data.rateLimited) {
                    importStatus.textContent = `Importerade ${imported} kvitton, ${data.remaining} återstår. Kivra begränsar antalet hämtningar; fortsätter om 20 sekunder…`;
                    await new Promise(resolve => setTimeout(resolve, 20000));
                    if (current !== generation) return;
                }
                importStatus.textContent = `Importerade ${imported} kvitton, ${data.remaining} återstår…`;
            }
            const parts = [`${imported} nya kvitton importerades`];
            if (alreadySaved) parts.push(`${alreadySaved} var redan importerade`);
            if (failed) parts.push(`${failed} kunde inte importeras`);
            if (unsupported) parts.push(`${unsupported} saknar datum eller nyckel i Kivra`);
            importStatus.textContent = parts.join(', ') + '.';
            done.hidden = imported === 0;
        } catch (error) {
            if (current === generation) importStatus.textContent = (imported ? `${imported} kvitton importerades innan importen avbröts. ` : '') + (error.message || 'Importen misslyckades.');
        } finally { setBusy(false); }
    });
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
