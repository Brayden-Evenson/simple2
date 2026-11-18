(() => {
    "use strict";
    window.simple2 = Object.freeze({
        clearVerificationQuery() {
            // Preserve Blazor's history state, but never keep an email token in the address bar.
            history.replaceState(history.state, "", location.pathname);
        },
        captureScroll(element) {
            return element ? [element.scrollTop, element.scrollHeight] : [0, 0];
        },
        restoreScroll(element, top, height) {
            if (element) element.scrollTop = top + element.scrollHeight - height;
        },
        scrollToEnd(element) {
            if (element) element.scrollTop = element.scrollHeight;
        },
        focusById(id) {
            (document.getElementById(id) ?? document.getElementById("main-content"))?.focus({ preventScroll: true });
        }
    });
    document.addEventListener("keydown", event => {
        if (!(event.target instanceof Element)) return;
        if (event.target.closest('[role="tablist"]') && ["ArrowLeft", "ArrowRight", "Home", "End"].includes(event.key)) {
            event.preventDefault();
        }
        if (event.key !== "Enter" || !(event.ctrlKey || event.metaKey) || event.repeat) return;
        const composer = event.target.closest("textarea[data-chat-composer]");
        if (!composer) return;
        event.preventDefault(); // Plain Enter remains an ordinary multiline edit.
        const form = composer.form;
        if (form && !form.querySelector('button[type="submit"]')?.disabled) form.requestSubmit();
    });
})();
