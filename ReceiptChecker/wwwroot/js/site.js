"use strict";

const uploadAction = document.querySelector(".upload-action");
if (uploadAction) {
    document.addEventListener("click", event => {
        if (uploadAction.open && !uploadAction.contains(event.target)) uploadAction.open = false;
    });
    document.addEventListener("keydown", event => {
        if (event.key !== "Escape" || event.defaultPrevented || !uploadAction.open) return;
        const restoreFocus = uploadAction.contains(document.activeElement);
        uploadAction.open = false;
        if (restoreFocus) uploadAction.querySelector("summary").focus();
    });
}

const receiptForm = document.getElementById("receipt-form");
if (receiptForm) {
    const filesInput = document.getElementById("receipts");
    const status = document.getElementById("file-status");
    const button = document.getElementById("analyze-button");

    function validateFiles() {
        const files = Array.from(filesInput.files);
        let error = "";
        if (files.length > 100 || files.reduce((total, file) => total + file.size, 0) > 50 * 1024 * 1024) {
            error = "Välj högst 100 PDF-filer och högst 50 MB totalt.";
        } else if (files.some(file => !file.name.toLowerCase().endsWith(".pdf") || file.size === 0 || file.size > 10 * 1024 * 1024)) {
            error = "Varje fil måste vara en PDF som inte är tom och inte är större än 10 MB.";
        }
        filesInput.setCustomValidity(error);
        const selectionStatus = files.length === 1 ? "1 kvitto valt. Klart att analyseras." : files.length ? `${files.length} kvitton valda. Klara att analyseras.` : "";
        status.textContent = error || selectionStatus;
        return !error;
    }

    filesInput.addEventListener("change", validateFiles);
    receiptForm.addEventListener("submit", event => {
        if (!validateFiles()) {
            event.preventDefault();
            filesInput.reportValidity();
            return;
        }
        button.disabled = true;
        button.textContent = "Läser kvitton…";
        status.textContent = "Kvittona behandlas lokalt på den här servern. Större uppladdningar kan ta en stund.";
    });
    window.addEventListener("pageshow", () => {
        button.disabled = false;
        button.innerHTML = "Analysera kvitton <span aria-hidden=\"true\">&rarr;</span>";
        validateFiles();
    });
}

let categorySaving = null;
let periodSequence = 0;

function showSaveToast(message, isError = false) {
    const container = document.querySelector("[data-toast-container]");
    const toast = document.createElement("div");
    toast.className = `save-toast${isError ? " error" : ""}`;
    const text = document.createElement("span");
    text.textContent = message;
    const close = document.createElement("button");
    close.type = "button";
    close.setAttribute("aria-label", "Stäng meddelande");
    close.textContent = "×";
    close.addEventListener("click", () => toast.remove());
    toast.append(text, close);
    container.appendChild(toast);
    if (!isError) setTimeout(() => toast.remove(), 5000);
}

function initializeResults(root, preservedFilter = null) {
const filterState = preservedFilter ?? { visibility: new Map(), active: false };
const chart = root.querySelector("[data-chart]");
if (chart && chart.querySelector(".legend-chip")) {
    const money = new Intl.NumberFormat("sv-SE", { minimumFractionDigits: 2, maximumFractionDigits: 2 });
    const percent = new Intl.NumberFormat("sv-SE", { minimumFractionDigits: 1, maximumFractionDigits: 1 });
    const formatMoney = value => `${money.format(value)} kr`;
    const segments = Array.from(chart.querySelectorAll(".donut-segment"));
    const items = Array.from(chart.querySelectorAll(".legend-chip")).map(chip => ({
        chip,
        segment: segments[Number(chip.dataset.index)],
        name: chip.dataset.category,
        label: chip.dataset.categoryLabel,
        amount: Number(chip.dataset.amount),
        visible: filterState.visibility.has(chip.dataset.category)
            ? filterState.visibility.get(chip.dataset.category) : !filterState.active
    }));
    const centerLabel = chart.querySelector("[data-center-label]");
    const centerAmount = chart.querySelector("[data-center-amount]");
    const centerDetail = chart.querySelector("[data-center-detail]");
    const productRows = Array.from(root.querySelectorAll("[data-product-category]"));
    const productStatus = root.querySelector("[data-product-filter-status]");
    let total = 0;

    function showCenter(focused) {
        const active = focused && focused.visible ? focused : null;
        const visible = items.filter(item => item.visible);
        if (active) {
            centerLabel.textContent = active.label;
            centerAmount.textContent = formatMoney(active.amount);
            centerDetail.textContent = `${percent.format(active.amount / total * 100)}% av visat`;
        } else {
            centerLabel.textContent = visible.length === items.length ? "Summa" : "Valda";
            centerAmount.textContent = visible.length ? formatMoney(total) : "–";
            centerDetail.textContent = visible.length ? `${visible.length} av ${items.length} kategorier` : "Välj en kategori";
        }
        for (const item of items) {
            const isActive = item === active;
            item.segment.classList.toggle("active", isActive);
            item.segment.classList.toggle("dim", Boolean(active) && !isActive);
            item.chip.classList.toggle("active", isActive);
        }
    }

    function render() {
        const visible = items.filter(item => item.visible);
        total = visible.reduce((sum, item) => sum + item.amount, 0);
        const gap = visible.length > 1 ? 0.6 : 0;
        let start = 0;
        for (const item of items) {
            item.chip.setAttribute("aria-pressed", String(item.visible));
            const share = item.visible && total > 0 ? item.amount / total * 100 : 0;
            const length = share > 0 ? Math.max(share - gap, 0.05) : 0;
            item.segment.setAttribute("stroke-dasharray", `${length} ${100 - length}`);
            item.segment.setAttribute("stroke-dashoffset", String(25 - start));
            item.chip.querySelector("[data-share]").textContent = share > 0 ? `${percent.format(share)}%` : "Dold";
            start += share;
        }
        const selected = new Set(items.filter(item => item.visible).map(item => item.name));
        let shown = 0;
        for (const row of productRows) {
            row.hidden = filterState.active && !selected.has(row.dataset.productCategory);
            if (!row.hidden) shown++;
        }
        if (productStatus) {
            productStatus.textContent = filterState.active ? `Visar ${shown} av ${productRows.length} produkter i valda kategorier.` : "";
        }
        showCenter(null);
    }

    function updateFilter() {
        for (const item of items) filterState.visibility.set(item.name, item.visible);
        filterState.active = items.some(item => !item.visible);
        if (!filterState.active) filterState.visibility.clear();
        render();
    }

    for (const item of items) {
        item.chip.addEventListener("click", () => { item.visible = !item.visible; updateFilter(); showCenter(item); });
        item.chip.addEventListener("mouseenter", () => showCenter(item));
        item.chip.addEventListener("focus", () => showCenter(item));
        item.chip.addEventListener("mouseleave", () => showCenter(null));
        item.chip.addEventListener("blur", () => showCenter(null));
        item.segment.addEventListener("mouseenter", () => showCenter(item));
        item.segment.addEventListener("mouseleave", () => showCenter(null));
        item.segment.addEventListener("click", () => {
            const onlyThis = items.every(other => other.visible === (other === item));
            for (const other of items) other.visible = onlyThis || other === item;
            updateFilter();
            showCenter(item);
        });
    }
    chart.querySelector("[data-chart-all]").addEventListener("click", () => { items.forEach(item => { item.visible = true; }); updateFilter(); });
    chart.querySelector("[data-chart-none]").addEventListener("click", () => { items.forEach(item => { item.visible = false; }); updateFilter(); });
    chart.querySelector("[data-chart-actions]").hidden = false;
    render();
}

for (const form of root.querySelectorAll(".category-form")) {
    const select = form.querySelector(".category-select");
    const save = form.querySelector(".category-save");
    const previousValue = select.value;
    save.hidden = true;
    select.disabled = Boolean(categorySaving);
    select.addEventListener("change", () => form.requestSubmit());
    form.addEventListener("submit", async event => {
        event.preventDefault();
        if (categorySaving) return;
        ++periodSequence;
        periodRequest?.abort();
        const body = new FormData(form);
        const product = body.get("product");
        const periodControls = document.querySelectorAll(".period-form select, .period-form button");
        root.querySelectorAll(".category-select").forEach(control => { control.disabled = true; });
        periodControls.forEach(control => { control.disabled = true; });
        let saved = false;
        let rejected = false;
        categorySaving = (async () => {
            try {
                const response = await fetch(form.action, {
                    method: "POST",
                    body,
                    headers: { "X-Requested-With": "XMLHttpRequest" }
                });
                rejected = response.status === 400;
                if (!response.ok || response.headers.get("X-Category-Saved") !== "true")
                    throw new Error(`Category request failed with status ${response.status}`);
                saved = true;
                const html = await response.text();
                const next = new DOMParser().parseFromString(html, "text/html");
                const nextChart = next.querySelector("[data-period-results] [data-chart]");
                const nextProducts = next.querySelector("[data-period-results] .products-panel");
                const nextExport = next.querySelector("[data-period-results] #export-data");
                const currentTables = root.querySelectorAll("[data-receipt-items]");
                const nextTables = next.querySelectorAll("[data-period-results] [data-receipt-items]");
                if (!nextChart || !nextProducts || !nextExport || currentTables.length !== nextTables.length)
                    throw new Error("Category response did not contain the expected results.");
                nextProducts.open = root.querySelector(".products-panel").open;
                root.querySelector("[data-chart]").replaceWith(document.importNode(nextChart, true));
                root.querySelector(".products-panel").replaceWith(document.importNode(nextProducts, true));
                root.querySelector("#export-data").value = nextExport.value;
                currentTables.forEach((table, index) => table.replaceChildren(...Array.from(nextTables[index].childNodes, node => document.importNode(node, true))));
                initializeResults(root, filterState);
                showSaveToast(`Kategorin för ${product} har sparats.`);
            } catch (error) {
                console.error("Kunde inte uppdatera kategorivyn", error);
                if (!saved) select.value = previousValue;
                showSaveToast(saved
                    ? "Kategorin sparades, men vyn kunde inte uppdateras. Ladda om sidan."
                    : rejected ? "Kategorin kunde inte sparas. Ladda om sidan och försök igen."
                    : "Kategorin kunde inte bekräftas. Kontrollera anslutningen och ladda om sidan innan du försöker igen.", true);
            }
        })();
        await categorySaving;
        categorySaving = null;
        root.querySelectorAll(".category-select").forEach(control => { control.disabled = false; });
        periodControls.forEach(control => { control.disabled = false; });
    });
}

const exportButton = root.querySelector("#export-button");
const exportData = root.querySelector("#export-data");
if (exportButton && exportData && !exportButton.dataset.initialized) {
    exportButton.dataset.initialized = "true";
    exportButton.hidden = false;
    exportButton.addEventListener("click", () => {
        const status = root.querySelector("#export-status");
        try {
            const report = new Blob([exportData.value], { type: "application/json;charset=utf-8" });
            const url = URL.createObjectURL(report);
            const link = document.createElement("a");
            link.href = url;
            link.download = "kvittokollen-resultat.json";
            document.body.appendChild(link);
            link.click();
            link.remove();
            setTimeout(() => URL.revokeObjectURL(url), 1000);
            status.textContent = "Nedladdningen har startat. Granska rapporten innan du delar den.";
        } catch (error) {
            console.error("Kunde inte skapa kvittorapporten", error);
            status.textContent = "Rapporten kunde inte skapas. Prova en annan webbläsare eller kontrollera webbläsarens konsol.";
        }
    });
}
}

const periodResults = document.querySelector("[data-period-results]");
if (periodResults) initializeResults(periodResults);

const historyChart = document.querySelector(".history-chart");
const periodSelect = document.getElementById("period");
const periodStatus = document.querySelector("[data-period-status]");
let periodRequest;

async function loadPeriod(url, updateHistory = true) {
    if (!periodResults) return;
    const sequence = ++periodSequence;
    if (categorySaving) await categorySaving;
    if (sequence !== periodSequence) return;

    const target = new URL(url, window.location.href);
    periodRequest?.abort();
    const controller = new AbortController();
    periodRequest = controller;
    periodResults.setAttribute("aria-busy", "true");
    if (periodStatus) periodStatus.textContent = `Laddar sammanställningen för ${target.searchParams.get("period") || "hela perioden"}.`;

    try {
        const response = await fetch(target, {
            signal: controller.signal,
            headers: { "X-Requested-With": "XMLHttpRequest" }
        });
        if (!response.ok) throw new Error(`Period request failed with status ${response.status}`);

        const documentText = await response.text();
        const nextDocument = new DOMParser().parseFromString(documentText, "text/html");
        const nextResults = nextDocument.querySelector("[data-period-results]");
        if (!nextResults) throw new Error("Period response did not contain results.");

        const currentProducts = periodResults.querySelector(".products-panel");
        const nextProducts = nextResults.querySelector(".products-panel");
        if (currentProducts && nextProducts) nextProducts.open = currentProducts.open;
        periodResults.replaceChildren(...Array.from(nextResults.childNodes, node => document.importNode(node, true)));
        if (periodSelect) periodSelect.value = nextDocument.querySelector("#period")?.value ?? "";
        const selectedMonth = target.searchParams.get("period");
        for (const month of document.querySelectorAll("[data-history-month]")) {
            const selected = month.dataset.historyMonth === selectedMonth;
            month.classList.toggle("selected", selected);
            month.setAttribute("aria-current", String(selected));
        }
        if (updateHistory) window.history.pushState({ period: selectedMonth }, "", target.pathname + target.search + target.hash);
        if (periodStatus) periodStatus.textContent = `Visar sammanställningen för ${selectedMonth || "hela perioden"}.`;
        initializeResults(periodResults);
    } catch (error) {
        if (error.name === "AbortError") return;
        console.error("Kunde inte uppdatera periodvyn", error);
        window.location.assign(target.href);
    } finally {
        if (periodRequest === controller) {
            periodRequest = null;
            periodResults.removeAttribute("aria-busy");
        }
    }
}

if (historyChart && periodResults) {
    historyChart.addEventListener("click", event => {
        const link = event.target instanceof Element ? event.target.closest("a[data-history-month]") : null;
        if (!link || event.button !== 0 || event.metaKey || event.ctrlKey || event.shiftKey || event.altKey || link.target) return;
        event.preventDefault();
        const target = new URL(link.href, window.location.href);
        if (target.pathname === window.location.pathname && target.search === window.location.search) return;
        loadPeriod(target);
    });
    window.addEventListener("popstate", () => loadPeriod(window.location.href, false));
}
