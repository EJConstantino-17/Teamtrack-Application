const historyFilters = document.querySelector("[data-history-filters]");

if (historyFilters) {
    historyFilters.addEventListener("change", event => {
        if (event.target.matches("select, input[type=date]")) {
            historyFilters.requestSubmit();
        }
    });
}
