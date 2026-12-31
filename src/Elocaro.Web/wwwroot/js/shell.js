// Behavior of the app frame that CSS cannot do: close menus, reset the scroll position of the content area on
// navigation, bring the active tab into view. Everything else works without JavaScript.
(function () {
    // Called from Blazor pages: bring a section into view (gently, unless the user prefers reduced motion).
    window.elocaroScrollTo = (id) => {
        const target = document.getElementById(id);
        if (target) {
            target.scrollIntoView({ block: 'start', behavior: matchMedia('(prefers-reduced-motion: reduce)').matches ? 'auto' : 'smooth' });
        }
    };

    const closeMenus = (except) => {
        document.querySelectorAll('details.mobile-navigation[open], details.user-menu[open]').forEach((menu) => {
            if (menu !== except) {
                menu.removeAttribute('open');
            }
        });
    };

    // The main action of a page is a floating button on the smartphone: while scrolling down it steps aside (CSS: html[data-scrolling-down]).
    const scrolled = new WeakMap();
    document.addEventListener('scroll', (event) => {
        const area = event.target;
        if (!(area instanceof Element) || !area.classList.contains('content')) {
            return;
        }

        const before = scrolled.get(area) ?? 0;
        const now = area.scrollTop;
        if (Math.abs(now - before) < 12) {
            return;
        }

        scrolled.set(area, now);
        document.documentElement.toggleAttribute('data-scrolling-down', now > before && now > 80);
    }, true);

    // MudBlazor tab bars (detail pages) scroll natively on phones: keep the active tab inside the visible part.
    // The server re-renders the bar after a click, so look again a few times.
    // A finger or wheel moving the bar wins: the active tab is not brought back while (and shortly after) the user scrolls it.
    let tabsMovedAt = 0;
    const userMovesTabs = () => { tabsMovedAt = Date.now(); };
    document.addEventListener('touchmove', (event) => {
        if (event.target instanceof Element && event.target.closest('.detail-tabs .mud-tabs-tabbar')) {
            userMovesTabs();
        }
    }, { passive: true });
    document.addEventListener('wheel', (event) => {
        if (event.target instanceof Element && event.target.closest('.detail-tabs .mud-tabs-tabbar')) {
            userMovesTabs();
        }
    }, { passive: true });

    const revealMudTab = () => {
        if (Date.now() - tabsMovedAt < 2500) {
            return;
        }

        document.querySelectorAll('.detail-tabs .mud-tab-active').forEach((tab) => {
            const box = tab.closest('.mud-tabs-tabbar-content');
            if (!box || box.scrollWidth <= box.clientWidth) {
                return;
            }

            const tabBox = tab.getBoundingClientRect();
            const view = box.getBoundingClientRect();
            if (tabBox.left < view.left || tabBox.right > view.right) {
                box.scrollTo({ left: box.scrollLeft + (tabBox.left - view.left) - (view.width - tabBox.width) / 2, behavior: 'smooth' });
            }
        });
    };

    document.addEventListener('click', (event) => {
        if (event.target instanceof Element && event.target.closest('.detail-tabs .mud-tab') && Date.now() - tabsMovedAt > 400) {
            [80, 300, 700].forEach((delay) => setTimeout(revealMudTab, delay));
        }
    });

    const revealActiveTab = () => {
        document.querySelectorAll('.tab-bar a.active').forEach((tab) => {
            tab.scrollIntoView({ block: 'nearest', inline: 'center' });
        });
    };

    document.addEventListener('click', (event) => {
        const target = event.target instanceof Element ? event.target : null;
        closeMenus(target ? target.closest('details.mobile-navigation, details.user-menu') : null);
        if (target && target.closest('details.mobile-navigation a')) {
            closeMenus(null);
        }
    });

    // Select-all box of a static table: <input type="checkbox" data-select-all="#form .row-select"> ticks every enabled box of that selector.
    document.addEventListener('change', (event) => {
        const all = event.target instanceof Element ? event.target.closest('[data-select-all]') : null;
        if (!all) {
            return;
        }

        document.querySelectorAll(all.getAttribute('data-select-all')).forEach((box) => {
            if (box instanceof HTMLInputElement && !box.disabled) {
                box.checked = all.checked;
            }
        });
    });

    // Copy buttons: <button data-copy="#selector"> copies the text of that element (secrets that are shown only once).
    document.addEventListener('click', async (event) => {
        const button = event.target instanceof Element ? event.target.closest('[data-copy]') : null;
        const source = button ? document.querySelector(button.getAttribute('data-copy')) : null;
        if (!button || !source) {
            return;
        }

        const text = source.textContent.trim();
        let done = false;
        try {
            await navigator.clipboard.writeText(text);
            done = true;
        } catch {
            const range = document.createRange();
            range.selectNodeContents(source);
            const selection = window.getSelection();
            selection.removeAllRanges();
            selection.addRange(range);
            done = document.execCommand('copy');
        }

        const label = button.querySelector('[data-copy-label]');
        if (label) {
            label.textContent = done ? 'Kopiert' : 'Markiert, bitte Strg+C';
            setTimeout(() => { label.textContent = 'Kopieren'; }, 2500);
        }
    });

    // Static pages can ask for a dialog to open on load (e.g. a form that came back with errors): <dialog data-open-on-load>.
    document.addEventListener('DOMContentLoaded', () => {
        document.querySelectorAll('dialog[data-open-on-load]').forEach((dialog) => {
            if (typeof dialog.showModal === 'function' && !dialog.open) {
                dialog.showModal();
            }
        });
    });

    // Info dialogs (Components/Common/InfoDialog.razor): native <dialog>, so focus handling and Esc come from the browser.
    document.addEventListener('click', (event) => {
        const target = event.target instanceof Element ? event.target : null;
        if (!target) {
            return;
        }

        const opener = target.closest('[data-info-dialog]');
        if (opener) {
            const dialog = document.getElementById(opener.getAttribute('data-info-dialog'));
            if (dialog && typeof dialog.showModal === 'function' && !dialog.open) {
                dialog.showModal();
            }
            return;
        }

        if (target.closest('[data-info-close]')) {
            target.closest('dialog')?.close();
            return;
        }

        // A click on the backdrop lands on the dialog element itself.
        if (target instanceof HTMLDialogElement && target.classList.contains('info-dialog')) {
            target.close();
        }
    });

    // Insert buttons (template editor): put the text at the cursor of the target field; Blazor takes the value over via input/change.
    document.addEventListener('click', (event) => {
        const button = event.target instanceof Element ? event.target.closest('[data-insert]') : null;
        const area = button ? document.querySelector(button.getAttribute('data-insert-target') || 'textarea') : null;
        if (!button || !area) {
            return;
        }

        const text = button.getAttribute('data-insert');
        const start = area.selectionStart ?? area.value.length;
        const end = area.selectionEnd ?? start;
        area.setRangeText(text, start, end, 'end');
        area.focus();
        area.dispatchEvent(new Event('input', { bubbles: true }));
        area.dispatchEvent(new Event('change', { bubbles: true }));
    });

    document.addEventListener('keydown', (event) => {
        if (event.key === 'Escape') {
            closeMenus(null);
        }

        // Ctrl+K / Cmd+K opens the quick search
        if ((event.ctrlKey || event.metaKey) && event.key.toLowerCase() === 'k') {
            const trigger = Array.from(document.querySelectorAll('.quick-search-trigger')).find((button) => button.offsetParent !== null);
            if (trigger) {
                event.preventDefault();
                trigger.click();
            }
        }
    });

    const afterNavigation = () => {
        closeMenus(null);
        const content = document.getElementById('content');
        if (content && !location.hash) {
            content.scrollTop = 0;
        }
        revealActiveTab();
        releaseForms();
    };

    // Slow page changes (enhanced navigation): CSS shows a progress bar at the top after a short delay.
    const navigating = (on) => document.documentElement.classList.toggle('is-navigating', on);
    const watchNavigation = () => {
        window.Blazor.addEventListener('enhancednavigationstart', () => navigating(true));
        window.Blazor.addEventListener('enhancednavigationend', () => navigating(false));
    };

    if (window.Blazor && typeof window.Blazor.addEventListener === 'function') {
        watchNavigation();
        window.Blazor.addEventListener('enhancednavigationend', afterNavigation);
    } else {
        document.addEventListener('DOMContentLoaded', () => {
            if (window.Blazor && typeof window.Blazor.addEventListener === 'function') {
                watchNavigation();
                window.Blazor.addEventListener('enhancednavigationend', afterNavigation);
            }
        });
    }

    // File fields of static forms (data-max-bytes, all files of the field together): a selection above the limit is refused before it is
    // sent. The web server would cut the request off with an empty page, and everything typed would be lost. Checked again on submit,
    // because Blazor sets novalidate on forms it validates itself.
    const fitsLimit = (field) => {
        const size = Array.from(field.files).reduce((sum, file) => sum + file.size, 0);
        field.setCustomValidity(size > Number(field.dataset.maxBytes) ? field.dataset.maxBytesText : '');
        return field.reportValidity();
    };
    document.addEventListener('change', (event) => {
        if (event.target instanceof HTMLInputElement && event.target.matches('input[type=file][data-max-bytes]')) {
            fitsLimit(event.target);
        }
    });

    // Static forms (method="post", no circuit): a second submit - double click, Enter plus click - would run the action twice
    // (book a payment, send a mail, delete). The first submit locks the form and disables the button that triggered it, after the
    // browser has taken the button's name/value for the request. The form is released again when the page was replaced by an enhanced
    // navigation (afterNavigation), when it comes back from the back/forward cache, and after a few seconds (a response that is a file download leaves the page as it is).
    const lockedForms = new Set();
    const releaseForm = (form) => {
        form.removeAttribute('data-submitting');
        form.querySelectorAll('[data-locked-by-submit]').forEach((button) => {
            button.disabled = false;
            button.removeAttribute('data-locked-by-submit');
        });
        lockedForms.delete(form);
    };
    const releaseForms = () => Array.from(lockedForms).forEach(releaseForm);

    document.addEventListener('submit', (event) => {
        const form = event.target;
        // Only forms the server handles on its own (an action URL, or a named form of a static page). The EditForm of an interactive
        // page or dialog also says method="post", but the circuit handles it and the page locks it with ActionGate.
        const isStatic = form instanceof HTMLFormElement && (form.hasAttribute('action') || form.querySelector('input[name="_handler"]') !== null);
        if (!isStatic || form.method.toLowerCase() !== 'post' || form.hasAttribute('data-allow-resubmit')) {
            return;
        }

        if (!Array.from(form.querySelectorAll('input[type=file][data-max-bytes]')).every(fitsLimit)) {
            event.preventDefault();
            event.stopImmediatePropagation();
            return;
        }

        if (form.hasAttribute('data-submitting')) {
            event.preventDefault();
            event.stopImmediatePropagation();
            return;
        }

        form.setAttribute('data-submitting', '');
        lockedForms.add(form);
        const submitter = event.submitter;
        setTimeout(() => {
            // Nothing was sent: Blazor's validation in the browser refused the form. (An enhanced form is always sent by script.)
            if (event.defaultPrevented && !form.hasAttribute('data-enhance')) {
                releaseForm(form);
                return;
            }

            if (submitter instanceof HTMLElement && 'disabled' in submitter && !submitter.disabled) {
                submitter.disabled = true;
                submitter.setAttribute('data-locked-by-submit', '');
            }
        }, 0);
        setTimeout(() => releaseForm(form), 6000);
    }, true);
    window.addEventListener('pageshow', releaseForms);

    document.addEventListener('DOMContentLoaded', revealActiveTab);

    // Tables become card lists on smartphones: every cell gets the text of its column header as a label
    // (CSS shows it below 700 px). Tables with merged cells stay tables.
    const labelTables = () => {
        document.querySelectorAll('table.data-table').forEach((table) => {
            if (table.hasAttribute('data-nostack') || table.querySelector('[rowspan], [colspan]')) {
                return;
            }

            const heads = Array.from(table.querySelectorAll('thead th')).map((th) => th.textContent.trim());
            if (heads.length === 0) {
                return;
            }

            table.classList.add('stackable');
            table.querySelectorAll('tbody tr:not([data-labelled])').forEach((row) => {
                row.dataset.labelled = '1';
                Array.from(row.children).forEach((cell, index) => {
                    if (cell.tagName === 'TD' && heads[index]) {
                        cell.dataset.label = heads[index];
                    }
                });
            });
        });
    };

    let scheduled = false;
    new MutationObserver(() => {
        if (!scheduled) {
            scheduled = true;
            requestAnimationFrame(() => {
                scheduled = false;
                labelTables();
                revealMudTab();
            });
        }
    }).observe(document.documentElement, { childList: true, subtree: true });
    document.addEventListener('DOMContentLoaded', labelTables);
})();
