"use strict";

const receiptForm = document.getElementById("receipt-form");
if (receiptForm) {
    const filesInput = document.getElementById("receipts");
    const status = document.getElementById("file-status");
    const button = document.getElementById("analyze-button");

    function validateFiles() {
        const files = Array.from(filesInput.files);
        let error = "";
        if (files.length > 100 || files.reduce((total, file) => total + file.size, 0) > 50 * 1024 * 1024) {
            error = "Choose at most 100 PDFs, up to 50 MB in total.";
        } else if (files.some(file => !file.name.toLowerCase().endsWith(".pdf") || file.size === 0 || file.size > 10 * 1024 * 1024)) {
            error = "Each file must be a non-empty PDF no larger than 10 MB.";
        }
        filesInput.setCustomValidity(error);
        status.textContent = error || (files.length ? `${files.length} receipt(s) selected. Ready to analyze.` : "");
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
        button.textContent = "Reading receipts...";
        status.textContent = "Processing locally on this server. Larger batches may take a moment.";
    });
    window.addEventListener("pageshow", () => {
        button.disabled = false;
        button.innerHTML = "Analyze receipts <span aria-hidden=\"true\">&rarr;</span>";
        validateFiles();
    });
}

const chart = document.querySelector("[data-chart]");
if (chart && chart.querySelector(".legend-chip")) {
    const money = new Intl.NumberFormat("sv-SE", { minimumFractionDigits: 2, maximumFractionDigits: 2 });
    const percent = new Intl.NumberFormat("sv-SE", { minimumFractionDigits: 1, maximumFractionDigits: 1 });
    const formatMoney = value => `${money.format(value)} kr`;
    const segments = Array.from(chart.querySelectorAll(".donut-segment"));
    const items = Array.from(chart.querySelectorAll(".legend-chip")).map(chip => ({
        chip,
        segment: segments[Number(chip.dataset.index)],
        name: chip.dataset.category,
        amount: Number(chip.dataset.amount),
        visible: true
    }));
    const centerLabel = chart.querySelector("[data-center-label]");
    const centerAmount = chart.querySelector("[data-center-amount]");
    const centerDetail = chart.querySelector("[data-center-detail]");
    const productRows = Array.from(document.querySelectorAll("[data-product-category]"));
    const productStatus = document.querySelector("[data-product-filter-status]");
    let total = 0;

    function showCenter(focused) {
        const active = focused && focused.visible ? focused : null;
        const visible = items.filter(item => item.visible);
        if (active) {
            centerLabel.textContent = active.name;
            centerAmount.textContent = formatMoney(active.amount);
            centerDetail.textContent = `${percent.format(active.amount / total * 100)}% of shown`;
        } else {
            centerLabel.textContent = visible.length === items.length ? "Total" : "Selected";
            centerAmount.textContent = visible.length ? formatMoney(total) : "–";
            centerDetail.textContent = visible.length ? `${visible.length} of ${items.length} categories` : "Pick a category";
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
            item.chip.querySelector("[data-share]").textContent = share > 0 ? `${percent.format(share)}%` : "Hidden";
            start += share;
        }
        const hidden = new Set(items.filter(item => !item.visible).map(item => item.name));
        const selected = new Set(items.filter(item => item.visible).map(item => item.name));
        let shown = 0;
        for (const row of productRows) {
            row.hidden = hidden.size > 0 && !selected.has(row.dataset.productCategory);
            if (!row.hidden) shown++;
        }
        if (productStatus) {
            productStatus.textContent = hidden.size ? `Showing ${shown} of ${productRows.length} products in the selected categories.` : "";
        }
        showCenter(null);
    }

    for (const item of items) {
        item.chip.addEventListener("click", () => { item.visible = !item.visible; render(); showCenter(item); });
        item.chip.addEventListener("mouseenter", () => showCenter(item));
        item.chip.addEventListener("focus", () => showCenter(item));
        item.chip.addEventListener("mouseleave", () => showCenter(null));
        item.chip.addEventListener("blur", () => showCenter(null));
        item.segment.addEventListener("mouseenter", () => showCenter(item));
        item.segment.addEventListener("mouseleave", () => showCenter(null));
        item.segment.addEventListener("click", () => {
            const onlyThis = items.every(other => other.visible === (other === item));
            for (const other of items) other.visible = onlyThis || other === item;
            render();
            showCenter(item);
        });
    }
    chart.querySelector("[data-chart-all]").addEventListener("click", () => { items.forEach(item => { item.visible = true; }); render(); });
    chart.querySelector("[data-chart-none]").addEventListener("click", () => { items.forEach(item => { item.visible = false; }); render(); });
    chart.querySelector("[data-chart-actions]").hidden = false;
    render();
}

// Category overrides save as soon as a new category is picked; the Save button
// remains only as a fallback when JavaScript is unavailable.
for (const form of document.querySelectorAll(".category-form")) {
    const select = form.querySelector(".category-select");
    const save = form.querySelector(".category-save");
    save.hidden = true;
    select.addEventListener("change", () => {
        select.disabled = true;
        form.appendChild(Object.assign(document.createElement("input"), { type: "hidden", name: "category", value: select.value }));
        form.submit();
    });
}

const exportButton = document.getElementById("export-button");
const exportData = document.getElementById("export-data");
if (exportButton && exportData) {
    exportButton.hidden = false;
    exportButton.addEventListener("click", () => {
        const status = document.getElementById("export-status");
        try {
            const report = new Blob([exportData.value], { type: "application/json;charset=utf-8" });
            const url = URL.createObjectURL(report);
            const link = document.createElement("a");
            link.href = url;
            link.download = "receiptchecker-results.json";
            document.body.appendChild(link);
            link.click();
            link.remove();
            setTimeout(() => URL.revokeObjectURL(url), 1000);
            status.textContent = "Download started. Review the report before sharing it.";
        } catch (error) {
            console.error("Could not create receipt report", error);
            status.textContent = "Could not create the report. Try another browser or check the browser console.";
        }
    });
}
