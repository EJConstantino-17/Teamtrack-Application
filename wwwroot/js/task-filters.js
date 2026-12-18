(function () {
    "use strict";

    function initializeTaskFilters(doc) {
        const filters = doc.querySelector("[data-task-filters]");
        if (!filters) return;
        const buttons = filters.querySelectorAll("[data-task-filter]");
        const tasks = doc.querySelectorAll("[data-task-status]");
        const empty = doc.querySelector("[data-task-empty]");
        filters.hidden = false;

        filters.addEventListener("click", event => {
            const selected = event.target.closest?.("[data-task-filter]");
            if (!selected || !filters.contains(selected)) return;
            for (const button of buttons) {
                button.setAttribute("aria-pressed", String(button === selected));
            }
            let visibleCount = 0;
            for (const task of tasks) {
                task.hidden = selected.dataset.taskFilter !== "all" && task.dataset.taskStatus !== selected.dataset.taskFilter;
                if (!task.hidden) visibleCount++;
            }
            if (empty) empty.hidden = visibleCount > 0;
        });
    }

    if (typeof module !== "undefined" && module.exports) {
        module.exports = { initializeTaskFilters };
    }
    if (typeof document !== "undefined") initializeTaskFilters(document);
})();
