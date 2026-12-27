/**
 * 日時要素（<time>）のローカライズ処理
 * UTCで記述された日時を、ブラウザの言語設定やタイムゾーンに合わせてフォーマット・表示を変換します。
 */
export function localizeTimes() {
    function formatLocalTime(el) {
        const d = new Date(el.getAttribute('datetime'));
        if (isNaN(d)) return;
        const opts = el.dataset.format === 'date'
            ? { year: 'numeric', month: '2-digit', day: '2-digit' }
            : { year: 'numeric', month: '2-digit', day: '2-digit', hour: '2-digit', minute: '2-digit' };
        el.textContent = d.toLocaleString(navigator.language, opts);
        el.title = d.toLocaleString(navigator.language);
        el.setAttribute('aria-label', el.title);
    }

    document.querySelectorAll('time.local-time').forEach(formatLocalTime);
}

function handleConfirmSubmit(e) {
    const form = e.target.closest('form[data-confirm]');
    if (!form) return;
    const msg = form.getAttribute('data-confirm');
    if (msg && !window.confirm(msg)) {
        e.preventDefault();
    }
}

function handleAutoSubmitChange(e) {
    const target = e.target;
    if (!target) return;

    const autoSubmitSelect = target.closest('select[data-auto-submit]');
    if (autoSubmitSelect && autoSubmitSelect.form) {
        autoSubmitSelect.form.submit();
    }
}

function handleCommonUiClick(e) {
    const target = e.target;
    if (!target || typeof target.closest !== 'function') return;

    // パネルの表示切り替え (ID指定)
    const togglePanelBtn = target.closest('[data-toggle-panel]');
    if (togglePanelBtn) {
        const targetId = togglePanelBtn.getAttribute('data-toggle-panel');
        const panel = document.getElementById(targetId);
        if (panel) {
            panel.hidden = !panel.hidden;
            togglePanelBtn.setAttribute('aria-expanded', String(!panel.hidden));
        }
        return;
    }

    // 次の要素の表示切り替え
    const toggleNextBtn = target.closest('[data-toggle-next]');
    if (toggleNextBtn) {
        const next = toggleNextBtn.nextElementSibling;
        if (next) {
            next.hidden = !next.hidden;
        }
        return;
    }

    // パスワード表示・非表示の切り替え
    const togglePasswordBtn = target.closest('[data-toggle-password]');
    if (togglePasswordBtn) {
        const input = togglePasswordBtn.closest('.input-group')?.querySelector('input');
        if (input) {
            const isHidden = input.type === 'password';
            input.type = isHidden ? 'text' : 'password';
            togglePasswordBtn.setAttribute('aria-pressed', String(isHidden));
            const label = isHidden ? togglePasswordBtn.dataset.labelHide : togglePasswordBtn.dataset.labelShow;
            if (label) {
                togglePasswordBtn.setAttribute('aria-label', label);
                togglePasswordBtn.title = label;
            }
            const img = togglePasswordBtn.querySelector('img');
            const iconSrc = isHidden ? togglePasswordBtn.dataset.iconHide : togglePasswordBtn.dataset.iconShow;
            if (img && iconSrc) {
                img.src = iconSrc;
            }
        }
        return;
    }

    // 親要素の削除（ステータスメッセージの閉じるボタン等）
    const dismissBtn = target.closest('[data-dismiss-parent]');
    if (dismissBtn) {
        const selector = dismissBtn.getAttribute('data-dismiss-parent');
        const targetEl = selector ? dismissBtn.closest(selector) : dismissBtn.parentElement;
        if (targetEl) {
            const parentPanel = targetEl.parentElement?.closest('.panel');
            targetEl.remove();
            if (parentPanel && parentPanel.children.length === 0) {
                parentPanel.remove();
            }
        }
        return;
    }

    // data-href を持つ要素のクリック遷移（Markdown本文プレビュー等）
    const clickableEl = target.closest('[data-href]');
    if (clickableEl) {
        if (e.defaultPrevented) return;
        if (target.closest('a, button, input, summary, label, .finder-thumbs img')) return;
        if (!e.ctrlKey && !e.metaKey && !e.shiftKey && !e.altKey && target.closest('.markdown-body img[role="button"]')) return;
        if (window.getSelection()?.toString()) return;

        const href = clickableEl.getAttribute('data-href');
        if (!href) return;

        if (e.ctrlKey || e.metaKey) {
            window.open(href, '_blank', 'noopener');
        } else {
            window.location.href = href;
        }
    }
}

export function initCommonUi() {
    // 確認ダイアログ付きフォーム送信
    document.addEventListener('submit', handleConfirmSubmit);

    // 選択変更時にフォームを自動送信
    document.addEventListener('change', handleAutoSubmitChange);

    document.addEventListener('click', handleCommonUiClick);
}
