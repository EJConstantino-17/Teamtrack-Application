// Please see documentation at https://learn.microsoft.com/aspnet/core/client-side/bundling-and-minification
// for details on configuring this project to bundle and minify static web assets.

// Support dialog commands on browsers without native invoker buttons.
if (!("commandForElement" in HTMLButtonElement.prototype)) {
    for (const button of document.querySelectorAll("button[commandfor][command]")) {
        button.addEventListener("click", () => {
            const dialog = document.getElementById(button.getAttribute("commandfor"));
            if (button.getAttribute("command") === "show-modal") dialog.showModal();
            if (button.getAttribute("command") === "close") dialog.close();
        });
    }
}
