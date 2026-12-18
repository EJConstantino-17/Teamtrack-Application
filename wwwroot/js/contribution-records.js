const contributions = document.querySelector("[data-contribution-workspace]");

if (contributions) {
    const links = contributions.querySelectorAll("[data-contributor-link]");
    const records = contributions.querySelectorAll("[data-contributor-record]");
    const recordsPane = contributions.querySelector("[data-contribution-records]");

    function showContributor() {
        const selected = Array.from(links).find(link => link.hash === window.location.hash) ?? links[0];
        if (!selected) return;

        for (const link of links) {
            if (link === selected) link.setAttribute("aria-current", "true");
            else link.removeAttribute("aria-current");
        }

        for (const record of records) {
            record.hidden = "#" + record.id !== selected.hash;
        }

        recordsPane.scrollTop = 0;
    }

    window.addEventListener("hashchange", showContributor);
    showContributor();
}
