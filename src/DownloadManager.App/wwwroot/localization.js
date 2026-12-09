window.fluxLocalization = {
    registerPasteShortcut(receiver) {
        this.unregisterPasteShortcut();
        this.pasteHandler = event => {
            // The WebView does not reliably surface Ctrl+V as a keydown event on every
            // keyboard layout, while its paste event always contains the clipboard text.
            const target = event.target;
            if (target instanceof Element && (target.closest("input, textarea, select, [contenteditable]:not([contenteditable='false'])") || target.closest("[role='dialog']"))) return;
            const text = event.clipboardData && event.clipboardData.getData("text/plain");
            if (text) receiver.invokeMethodAsync("PasteDownloadShortcutAsync", text).catch(() => {});
        };
        document.addEventListener("paste", this.pasteHandler, true);
    },
    unregisterPasteShortcut() {
        if (this.pasteHandler) document.removeEventListener("paste", this.pasteHandler, true);
        this.pasteHandler = null;
    },
    apply(language, title, error, reload, dismiss) {
        document.documentElement.lang = language;
        document.documentElement.dir = language === "en" ? "ltr" : "rtl";
        document.title = title;
        document.getElementById("blazor-error-message").textContent = error;
        document.querySelector("#blazor-error-ui .reload").textContent = reload;
        document.querySelector("#blazor-error-ui .dismiss").setAttribute("aria-label", dismiss);
    }
};

window.fluxTheme = {
    apply(theme) {
        document.documentElement.dataset.theme = theme === "light" ? "light" : "dark";
    }
};

document.addEventListener("input", event => {
    const el = event.target;
    if (!(el instanceof HTMLInputElement) || el.dataset.clampMax === undefined) return;
    const digits = el.value.replace(/[^\d]/g, "");
    if (digits.length === 0) {
        if (el.value !== "") el.value = "";
        return;
    }
    const max = parseInt(el.dataset.clampMax, 10);
    let num = parseInt(digits, 10);
    if (Number.isFinite(max) && num > max) num = max;
    const normalized = String(num);
    if (el.value !== normalized) el.value = normalized;
}, true);

document.addEventListener("focusout", event => {
    const el = event.target;
    if (!(el instanceof HTMLInputElement) || el.dataset.clampMin === undefined || el.dataset.clampMax === undefined) return;
    const min = parseInt(el.dataset.clampMin, 10);
    const max = parseInt(el.dataset.clampMax, 10);
    let num = parseInt(el.value, 10);
    if (Number.isNaN(num) || num < min) num = min;
    else if (num > max) num = max;
    const normalized = String(num);
    if (el.value !== normalized) {
        el.value = normalized;
        el.dispatchEvent(new Event("input", { bubbles: true }));
    }
}, true);
