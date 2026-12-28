// Runs before the page is drawn, so a dark page never flashes white. The choice is kept in this browser only.
(() => {
    const system = matchMedia('(prefers-color-scheme: dark)');
    let chosen = null;
    try { chosen = localStorage.getItem('theme'); } catch { /* storage is switched off: follow the system */ }

    const apply = () => document.documentElement.toggleAttribute('data-dark', chosen === 'dark' || (chosen !== 'light' && system.matches));

    window.theme = {
        get: () => chosen ?? '',
        set: value => {
            chosen = value || null;
            try {
                if (chosen) localStorage.setItem('theme', chosen);
                else localStorage.removeItem('theme');
            } catch { /* it holds until the page is closed */ }
            apply();
        },
    };
    system.addEventListener('change', apply);
    // Another tab of the app.
    addEventListener('storage', e => { if (e.key === 'theme' || e.key === null) { chosen = e.newValue; apply(); } });
    apply();
})();
