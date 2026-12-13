for (const type of ['click', 'change', 'input']) {
    document.addEventListener(type, (e) => {
        const el = e.target.closest(`[data-${type}]`);
        if (el) window[el.dataset[type]](...JSON.parse(el.dataset.args || '[]'));
    });
}
document.addEventListener('keydown', (e) => {
    const el = e.key === 'Enter' && e.target.closest('[data-enter]');
    if (el) window[el.dataset.enter]();
});
