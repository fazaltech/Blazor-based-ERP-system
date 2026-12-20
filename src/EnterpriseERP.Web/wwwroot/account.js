document.addEventListener("DOMContentLoaded", () => {
    const form = document.getElementById("login-form");
    if (!form) return;
    const password = document.getElementById("password");
    const toggle = document.getElementById("toggle-password");
    toggle?.addEventListener("click", () => {
        const show = password.type === "password";
        password.type = show ? "text" : "password";
        toggle.textContent = show ? "Hide" : "Show";
        toggle.setAttribute("aria-pressed", String(show));
    });
    form.addEventListener("submit", event => {
        if (!form.checkValidity()) {
            event.preventDefault();
            event.stopPropagation();
            form.classList.add("was-validated");
            return;
        }
        const button = document.getElementById("login-button");
        button.disabled = true;
        button.querySelector(".spinner-border")?.classList.remove("d-none");
        button.querySelector(".label").textContent = "Signing in…";
    });
});
