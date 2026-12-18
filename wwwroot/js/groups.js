(function (root, factory) {
    "use strict";
    const api = factory();
    if (typeof module === "object" && module.exports) module.exports = api;
    if (root && root.document) {
        const start = () => api.init(root.document);
        if (root.document.readyState === "loading") root.document.addEventListener("DOMContentLoaded", start, { once: true });
        else start();
    }
})(typeof globalThis !== "undefined" ? globalThis : this, function () {
    "use strict";
    const MEMBER_LIMIT = 12;
    function setText(element, value) { if (element) element.textContent = value || ""; }
    function rosterSelection(candidateIds, selectedIds, managerId) {
        const allowed = new Set(candidateIds);
        const selected = new Set(selectedIds);
        let error = "";
        if (Array.from(selected).some(id => !allowed.has(id))) error = "Choose members from the current roster candidates.";
        else if (!selected.has(managerId)) error = "Include the group manager in the confirmed roster.";
        else if (selected.size > MEMBER_LIMIT) error = "Select no more than 12 current group members, including the manager.";
        return { count: selected.size, valid: !error, error };
    }

    function initRosterForm(form) {
        if (form.dataset.groupReady === "true") return null;
        const checkboxes = Array.from(form.querySelectorAll("[data-group-roster-member]"));
        const count = form.querySelector("[data-group-roster-count]");
        const error = form.querySelector("[data-group-roster-error]");
        const submit = form.querySelector("[data-group-roster-submit]");
        if (!checkboxes.length || !count || !error || !submit) return null;
        form.dataset.groupReady = "true";
        function update() {
            const result = rosterSelection(checkboxes.map(input => input.value),
                checkboxes.filter(input => input.checked).map(input => input.value), form.dataset.groupManagerId);
            setText(count, result.count + " of 12 members selected.");
            setText(error, result.error);
            submit.disabled = !result.valid;
            return result;
        }
        for (const input of checkboxes) input.addEventListener("change", update);
        form.addEventListener("submit", event => {
            if (!update().valid) {
                event.preventDefault();
                const firstEditable = checkboxes.find(input => !input.disabled);
                if (firstEditable) firstEditable.focus();
            }
        });
        update();
        return { update };
    }

    function init(document) {
        for (const form of document.querySelectorAll("[data-group-roster-form]")) initRosterForm(form);
    }
    return { rosterSelection, initRosterForm, init };
});
