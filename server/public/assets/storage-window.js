(() => {
    'use strict';
    const tabs = document.querySelector('.analytics-tabs');
    const active = tabs?.querySelector('[aria-current="page"]');
    if (active && tabs.scrollWidth > tabs.clientWidth) {
        tabs.scrollLeft = active.getBoundingClientRect().left - tabs.getBoundingClientRect().left - (tabs.clientWidth - active.clientWidth) / 2;
    }
    const form = document.getElementById('analytics-window');
    if (!form) return;
    const valid = /^(?:[01]\d|2[0-3]):[0-5]\d$/;
    const summary = form.closest('details').querySelector('[data-window-summary]');
    const track = form.querySelector('.window-track');
    const minutes = value => Number(value.slice(0, 2)) * 60 + Number(value.slice(3));
    const clock = value => [Math.floor(value / 60), value % 60].map(n => String(n).padStart(2, '0')).join(':');
    function update() {
        const {from, to} = form.elements;
        const ready = valid.test(from.value) && valid.test(to.value);
        summary.textContent = '';
        track.hidden = !ready;
        if (!ready) return;
        const overnight = from.value > to.value;
        const full = from.value === to.value;
        summary.textContent = full ? summary.dataset.full :
            from.value + ' → ' + to.value + (overnight ? ' · ' + summary.dataset.overnight : '');
        const band = track.querySelector('.window-band');
        const left = minutes(from.value) / 1440 * 100;
        const right = minutes(to.value) / 1440 * 100;
        band.style.setProperty('--first', Math.min(left, right) + '%');
        band.style.setProperty('--last', Math.max(left, right) + '%');
        band.classList.toggle('overnight', overnight || full);
    }
    for (const slider of form.querySelectorAll('[data-clock]')) {
        const field = form.elements[slider.dataset.clock];
        slider.hidden = false;
        field.addEventListener('input', () => {
            if (valid.test(field.value)) {
                slider.value = minutes(field.value);
                slider.setAttribute('aria-valuetext', field.value);
            }
            update();
        });
        slider.addEventListener('input', () => {
            field.value = clock(Number(slider.value));
            slider.setAttribute('aria-valuetext', field.value);
            update();
        });
    }
    update();
})();
