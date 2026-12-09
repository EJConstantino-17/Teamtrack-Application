const filters = document.querySelector("[data-task-filters]");

if (filters) {
    const buttons = filters.querySelectorAll("[data-task-filter]");
    const rows = document.querySelectorAll("[data-task-status]");
    filters.hidden = false;

    filters.addEventListener("click", event => {
        const selected = event.target.closest("[data-task-filter]");
        if (!selected) return;

        for (const button of buttons) {
            button.setAttribute("aria-pressed", String(button === selected));
        }

        for (const row of rows) {
            row.hidden = selected.dataset.taskFilter !== "all" && row.dataset.taskStatus !== selected.dataset.taskFilter;
        }
    });
}
