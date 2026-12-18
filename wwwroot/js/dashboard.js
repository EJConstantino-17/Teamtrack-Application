const menus = document.querySelectorAll(".dashboard-account, .dashboard-project-switcher");

for (const menu of menus) {
    const trigger = menu.querySelector("summary");

    document.addEventListener("click", event => {
        if (menu.open && !menu.contains(event.target)) {
            menu.open = false;
        }
    });

    menu.addEventListener("keydown", event => {
        if (event.key === "Escape" && menu.open) {
            menu.open = false;
            trigger.focus();
        }
    });
}
