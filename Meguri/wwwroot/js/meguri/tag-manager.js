/**
 * タグ管理コンポーネント（投稿作成・編集の複数タグ管理 & 詳細・曖昧さ回避画面の単一タグ補完）
 */

function getI18n() {
    return window.MeguriI18n || {};
}

function formatText(template, value, fallback) {
    const base = template || fallback;
    return base.replace('{0}', value);
}

async function queryTagSuggestions(query, fandomId) {
    let url = '/Tag/Search?q=' + encodeURIComponent(query);
    if (fandomId && Number(fandomId) > 0) {
        url += '&fandomId=' + encodeURIComponent(fandomId);
    }
    const res = await fetch(url, {
        headers: { 'Accept': 'application/json' },
        credentials: 'same-origin'
    });
    if (!res.ok) return [];
    const data = await res.json();
    return Array.isArray(data) ? data : [];
}

function buildSuggestionRowContent(btn, item, includeConceptId) {
    const mainSpan = document.createElement('span');
    mainSpan.className = 'tag-suggestion-main';

    const nameSpan = document.createElement('span');
    nameSpan.className = 'tag-suggestion-name';
    nameSpan.textContent = item.matchedSynonym
        ? `${item.text} (${item.matchedSynonym})`
        : item.text;
    mainSpan.appendChild(nameSpan);

    if (item.hint) {
        const hintSpan = document.createElement('span');
        hintSpan.className = 'tag-suggestion-hint';
        hintSpan.textContent = item.hint;
        mainSpan.appendChild(hintSpan);
    }

    btn.appendChild(mainSpan);

    const metaSpan = document.createElement('span');
    metaSpan.className = 'tag-suggestion-meta';
    if (includeConceptId) {
        metaSpan.textContent = `#${item.conceptId} (${item.usageCount ?? 0})`;
    } else if (typeof item.usageCount === 'number') {
        metaSpan.textContent = String(item.usageCount);
    }
    btn.appendChild(metaSpan);
}

function renderInlineNewHomographCreator(container, rawText, onConfirm) {
    const i18n = getI18n();
    const wrapper = document.createElement('div');
    wrapper.className = 'tag-new-homograph-box';

    const toggleBtn = document.createElement('button');
    toggleBtn.type = 'button';
    toggleBtn.className = 'tag-suggestion-create-btn';
    toggleBtn.textContent = formatText(
        i18n.tagCreateNewHomographFormat,
        rawText,
        `+ Create new "${rawText}"...`
    );

    const formRow = document.createElement('div');
    formRow.className = 'tag-new-homograph-form';
    formRow.hidden = true;

    const descInput = document.createElement('input');
    descInput.type = 'text';
    descInput.className = 'form-control';
    descInput.maxLength = 200;
    descInput.placeholder = i18n.tagNewDescriptionPlaceholder || '';

    const confirmBtn = document.createElement('button');
    confirmBtn.type = 'button';
    confirmBtn.textContent = i18n.tagCreateNewAddBtn || 'Add';

    function submitNewConcept() {
        const desc = descInput.value.trim();
        onConfirm(desc || null);
    }

    toggleBtn.addEventListener('click', function () {
        formRow.hidden = !formRow.hidden;
        if (!formRow.hidden) {
            descInput.focus();
        }
    });

    descInput.addEventListener('keydown', function (e) {
        if (e.isComposing || e.keyCode === 229) return;
        if (e.key === 'Enter') {
            e.preventDefault();
            e.stopPropagation();
            submitNewConcept();
        }
    });

    confirmBtn.addEventListener('click', submitNewConcept);

    formRow.appendChild(descInput);
    formRow.appendChild(confirmBtn);
    wrapper.appendChild(toggleBtn);
    wrapper.appendChild(formRow);
    container.appendChild(wrapper);

    return {
        expand() {
            formRow.hidden = false;
            descInput.focus();
        }
    };
}

function toTrimmedString(value) {
    return typeof value === 'string' ? value.trim() : '';
}

function isInvalidPlaceholderTagText(value) {
    return !value || value.toLowerCase() === '[object object]';
}

export class TagManager {
    static selectedTags = [];
    static maxTags = 10;
    static lastQuery = '';
    static lastResults = [];

    static normalizeTagEntry(raw) {
        if (typeof raw === 'string') {
            const trimmed = raw.trim();
            if (isInvalidPlaceholderTagText(trimmed)) return null;
            return {
                text: trimmed,
                conceptId: null,
                createNewConcept: false,
                description: null,
                hint: null
            };
        }
        if (raw && typeof raw === 'object') {
            const text = toTrimmedString(raw.text ?? raw.Text);
            if (text.toLowerCase() === '[object object]') return null;

            const rawConceptId = raw.conceptId ?? raw.ConceptId;
            const conceptId = rawConceptId !== null && rawConceptId !== undefined && rawConceptId !== '' && Number(rawConceptId) > 0
                ? Number(rawConceptId)
                : null;
            const createNewConcept = Boolean(raw.createNewConcept ?? raw.CreateNewConcept);
            const description = toTrimmedString(raw.description ?? raw.Description) || null;
            const hint = toTrimmedString(raw.hint ?? raw.Hint) || description || null;

            if (!text && !conceptId) return null;
            return {
                text,
                conceptId: createNewConcept ? null : conceptId,
                createNewConcept,
                description,
                hint
            };
        }
        return null;
    }

    static init(initialTags) {
        this.selectedTags = [];
        this.lastQuery = '';
        this.lastResults = [];

        if (initialTags && Array.isArray(initialTags)) {
            for (const entry of initialTags) {
                const normalized = this.normalizeTagEntry(entry);
                if (normalized && this.selectedTags.length < this.maxTags && !this.isDuplicate(normalized)) {
                    this.selectedTags.push(normalized);
                }
            }
        }
        this.render();
        this.setupAutocomplete();
    }

    static isDuplicate(candidate) {
        if (candidate.conceptId && !candidate.createNewConcept) {
            return this.selectedTags.some(
                t => !t.createNewConcept && Number(t.conceptId) === Number(candidate.conceptId)
            );
        }
        const lower = candidate.text.toLowerCase();
        if (candidate.createNewConcept) {
            return this.selectedTags.some(
                t => t.createNewConcept &&
                    t.text.toLowerCase() === lower &&
                    (t.description || '') === (candidate.description || '')
            );
        }
        return this.selectedTags.some(
            t => !t.conceptId && !t.createNewConcept && t.text.toLowerCase() === lower
        );
    }

    static getFandomId() {
        const input = document.getElementById('tagInput');
        if (input && input.dataset.fandomId) {
            return input.dataset.fandomId;
        }
        const form = input ? input.closest('form') : null;
        const fandomField = form ? form.querySelector('input[name="FandomId"], select[name="FandomId"]') : null;
        return fandomField ? fandomField.value : null;
    }

    static clearInputAndSuggestions() {
        const tagInput = document.getElementById('tagInput');
        if (tagInput) tagInput.value = '';

        const suggestions = document.getElementById('tagSuggestions');
        if (suggestions) {
            suggestions.innerHTML = '';
            suggestions.style.display = 'none';
        }
    }

    static addTagItem(rawItem) {
        const item = this.normalizeTagEntry(rawItem);
        if (!item) return;

        if (this.selectedTags.length >= this.maxTags) {
            const fmt = getI18n().maxTagsAlertFormat || 'Up to {0} tags allowed.';
            alert(fmt.replace('{0}', this.maxTags));
            return;
        }

        if (!this.isDuplicate(item)) {
            this.selectedTags.push(item);
            this.render();
        }
        this.clearInputAndSuggestions();
    }

    static addTag(tagOrItem) {
        if (tagOrItem && typeof tagOrItem === 'object') {
            this.addTagItem(tagOrItem);
            return;
        }
        if (typeof tagOrItem === 'string') {
            this.addTagItem({ text: tagOrItem });
        }
    }

    static async addFromInput() {
        const input = document.getElementById('tagInput');
        if (!input) return;
        const raw = (input.value || '').trim();
        if (!raw) return;

        const lower = raw.toLowerCase();
        let data = this.lastResults;
        if (this.lastQuery !== lower) {
            try {
                data = await queryTagSuggestions(raw, this.getFandomId());
                this.lastQuery = lower;
                this.lastResults = data;
            } catch {
                data = [];
            }
        }

        const exactMatches = data.filter(d => d.exactMatch);
        if (exactMatches.length === 0) {
            this.addTagItem({ text: raw });
            return;
        }

        if (exactMatches.length === 1) {
            const match = exactMatches[0];
            const alreadySelected = this.isDuplicate({
                text: match.text || raw,
                conceptId: match.conceptId,
                createNewConcept: false
            });
            if (!alreadySelected) {
                this.addTagItem({
                    text: match.text || raw,
                    conceptId: match.conceptId,
                    createNewConcept: false,
                    description: match.description || null,
                    hint: match.hint || null
                });
                return;
            }
            // 既にその概念が選択済みの場合は、別概念の新規作成フォームを開いて案内する
            this.renderSuggestions(raw, data, { expandCreator: true });
            return;
        }

        // 同表記の既存タグ概念が2件以上ある場合は誤付与を防ぐため選択を促す
        this.renderSuggestions(raw, data, { showHomographPrompt: true });
    }

    static removeTagAt(index) {
        if (index < 0 || index >= this.selectedTags.length) return;
        this.selectedTags.splice(index, 1);
        this.render();
    }

    static render() {
        const container = document.getElementById('selectedTagsContainer');
        const hiddenInputsContainer = document.getElementById('hiddenTagsInputs');
        if (!container || !hiddenInputsContainer) return;

        container.innerHTML = '';
        hiddenInputsContainer.innerHTML = '';

        const i18n = getI18n();
        const removeLabel = i18n.removeLabel || 'Remove';
        const newBadgeText = i18n.tagNewBadge || 'New';

        this.selectedTags.forEach((tag, idx) => {
            const badge = document.createElement('span');
            badge.className = 'selected-tag-chip';

            const nameNode = document.createElement('span');
            nameNode.className = 'selected-tag-name';
            nameNode.textContent = tag.text;
            badge.appendChild(nameNode);

            if (tag.createNewConcept) {
                const newBadge = document.createElement('span');
                newBadge.className = 'selected-tag-new-badge';
                newBadge.textContent = newBadgeText;
                badge.appendChild(newBadge);
            }

            const displayHint = tag.createNewConcept ? tag.description : tag.hint;
            if (displayHint) {
                const hintNode = document.createElement('span');
                hintNode.className = 'selected-tag-hint';
                hintNode.textContent = displayHint;
                badge.appendChild(hintNode);
            }

            const removeBtn = document.createElement('button');
            removeBtn.type = 'button';
            removeBtn.setAttribute('aria-label', removeLabel);
            const removeIcon = document.createElement('img');
            removeIcon.src = '/icons/x.svg';
            removeIcon.alt = '';
            removeIcon.setAttribute('aria-hidden', 'true');
            removeIcon.className = 'icon';
            removeBtn.appendChild(removeIcon);
            removeBtn.addEventListener('click', function () {
                TagManager.removeTagAt(idx);
            });

            badge.appendChild(removeBtn);
            container.appendChild(badge);

            const fields = [
                [`TagItems[${idx}].Text`, tag.text],
                [`TagItems[${idx}].ConceptId`, tag.conceptId ? String(tag.conceptId) : ''],
                [`TagItems[${idx}].CreateNewConcept`, tag.createNewConcept ? 'true' : 'false'],
                [`TagItems[${idx}].Description`, tag.description || ''],
                [`TagItems[${idx}].Hint`, tag.hint || ''],
                [`Tags[${idx}]`, tag.text]
            ];

            for (const [name, value] of fields) {
                const hiddenInput = document.createElement('input');
                hiddenInput.type = 'hidden';
                hiddenInput.name = name;
                hiddenInput.value = value;
                hiddenInputsContainer.appendChild(hiddenInput);
            }
        });

        const countDisplay = document.getElementById('tagCountDisplay');
        if (countDisplay) {
            countDisplay.textContent = `${this.selectedTags.length}/${this.maxTags}`;
        }
    }

    static renderSuggestions(query, data, options = {}) {
        const suggestions = document.getElementById('tagSuggestions');
        if (!suggestions) return;

        suggestions.innerHTML = '';
        const hasResults = Array.isArray(data) && data.length > 0;
        if (!hasResults) {
            suggestions.style.display = 'none';
            return;
        }

        if (options.showHomographPrompt) {
            const notice = document.createElement('div');
            notice.className = 'tag-suggestion-notice';
            notice.textContent = formatText(
                getI18n().tagSelectHomographPromptFormat,
                query,
                `Multiple tags exist for "${query}". Please select one.`
            );
            suggestions.appendChild(notice);
        }

        for (const item of data) {
            const opt = document.createElement('button');
            opt.type = 'button';
            opt.className = 'tag-suggestion-item';
            buildSuggestionRowContent(opt, item, false);
            opt.addEventListener('click', function () {
                TagManager.addTagItem({
                    text: item.text,
                    conceptId: item.conceptId,
                    createNewConcept: false,
                    description: item.description || null,
                    hint: item.hint || null
                });
            });
            suggestions.appendChild(opt);
        }

        const hasExactMatch = data.some(d => d.exactMatch);
        if (hasExactMatch && query) {
            const creator = renderInlineNewHomographCreator(suggestions, query, function (description) {
                TagManager.addTagItem({
                    text: query,
                    conceptId: null,
                    createNewConcept: true,
                    description,
                    hint: description
                });
            });
            if (options.expandCreator && creator) {
                creator.expand();
            }
        }

        suggestions.style.display = '';
    }

    static setupAutocomplete() {
        const input = document.getElementById('tagInput');
        const suggestions = document.getElementById('tagSuggestions');
        if (!input || !suggestions) return;

        let timeout = null;

        async function fetchTagSuggestions(query) {
            try {
                const data = await queryTagSuggestions(query, TagManager.getFandomId());
                if (input.value.trim().toLowerCase() !== query.toLowerCase()) {
                    return;
                }
                TagManager.lastQuery = query.toLowerCase();
                TagManager.lastResults = data;
                TagManager.renderSuggestions(query, data);
            } catch (err) {
                console.error('Tag search error:', err);
            }
        }

        input.addEventListener('input', function () {
            clearTimeout(timeout);
            const query = input.value.trim();
            if (!query) {
                TagManager.lastQuery = '';
                TagManager.lastResults = [];
                suggestions.innerHTML = '';
                suggestions.style.display = 'none';
                return;
            }
            timeout = setTimeout(function () {
                fetchTagSuggestions(query);
            }, 220);
        });

        input.addEventListener('keydown', function (e) {
            if (e.isComposing || e.keyCode === 229) return;
            if (e.key === 'Enter' || e.key === ',') {
                e.preventDefault();
                TagManager.addFromInput();
            }
        });
    }
}

function setupSingleAutocompleteForm(form) {
    const mode = form.dataset.tagAutocomplete;
    const textInput = form.querySelector('[data-tag-autocomplete-input]');
    const suggestions = form.querySelector('.tag-autocomplete-suggestions');
    if (!textInput || !suggestions) return;

    const conceptInput = form.querySelector('[data-tag-autocomplete-concept-id]');
    const createNewInput = form.querySelector('input[name="createNewConcept"]');
    const descriptionInput = form.querySelector('input[name="description"]');
    const excludeConceptId = form.dataset.excludeConceptId ? Number(form.dataset.excludeConceptId) : null;
    const fandomId = form.dataset.fandomId || null;

    let timeout = null;
    let lastQuery = '';
    let lastFiltered = [];

    function hideSuggestions() {
        suggestions.innerHTML = '';
        suggestions.style.display = 'none';
    }

    function resetBoundConcept() {
        if (conceptInput) conceptInput.value = '';
        if (createNewInput) createNewInput.value = 'false';
        if (descriptionInput) descriptionInput.value = '';
    }

    function renderDropdown(query, items, showPrompt) {
        suggestions.innerHTML = '';
        const allowCreateNew = mode === 'add-post-tag' && items.some(d => d.exactMatch);
        if (items.length === 0 && !allowCreateNew) {
            suggestions.style.display = 'none';
            return;
        }

        if (showPrompt) {
            const notice = document.createElement('div');
            notice.className = 'tag-suggestion-notice';
            notice.textContent = formatText(
                getI18n().tagSelectHomographPromptFormat,
                query,
                `Multiple tags exist for "${query}". Please select one.`
            );
            suggestions.appendChild(notice);
        }

        for (const item of items) {
            const opt = document.createElement('button');
            opt.type = 'button';
            opt.className = 'tag-suggestion-item';
            buildSuggestionRowContent(opt, item, mode === 'merge');
            opt.addEventListener('click', function () {
                if (mode === 'merge') {
                    textInput.value = item.hint
                        ? `${item.text} — ${item.hint} (#${item.conceptId})`
                        : `${item.text} (#${item.conceptId})`;
                    if (conceptInput) conceptInput.value = String(item.conceptId);
                    hideSuggestions();
                } else if (mode === 'add-post-tag') {
                    textInput.value = item.text;
                    if (conceptInput) conceptInput.value = String(item.conceptId);
                    if (createNewInput) createNewInput.value = 'false';
                    if (descriptionInput) descriptionInput.value = '';
                    hideSuggestions();
                    form.requestSubmit();
                } else {
                    textInput.value = item.text;
                    if (conceptInput) conceptInput.value = String(item.conceptId);
                    hideSuggestions();
                }
            });
            suggestions.appendChild(opt);
        }

        if (allowCreateNew) {
            renderInlineNewHomographCreator(suggestions, query, function (desc) {
                textInput.value = query;
                if (conceptInput) conceptInput.value = '';
                if (createNewInput) createNewInput.value = 'true';
                if (descriptionInput) descriptionInput.value = desc || '';
                hideSuggestions();
                form.requestSubmit();
            });
        }

        suggestions.style.display = '';
    }

    async function loadSuggestions(query) {
        const raw = await queryTagSuggestions(query, fandomId);
        const filtered = excludeConceptId
            ? raw.filter(d => Number(d.conceptId) !== excludeConceptId)
            : raw;
        lastQuery = query.toLowerCase();
        lastFiltered = filtered;
        return filtered;
    }

    textInput.addEventListener('input', function () {
        resetBoundConcept();
        clearTimeout(timeout);
        const query = textInput.value.trim();
        if (!query) {
            lastQuery = '';
            lastFiltered = [];
            hideSuggestions();
            return;
        }
        timeout = setTimeout(async function () {
            try {
                const items = await loadSuggestions(query);
                if (textInput.value.trim().toLowerCase() === query.toLowerCase()) {
                    renderDropdown(query, items, false);
                }
            } catch (err) {
                console.error('Tag autocomplete error:', err);
            }
        }, 220);
    });

    if (mode === 'add-post-tag' || mode === 'relationship') {
        let bypassCheck = false;
        form.addEventListener('submit', async function (e) {
            if (bypassCheck) return;
            const hasExplicitConcept = conceptInput && conceptInput.value && Number(conceptInput.value) > 0;
            const isCreatingNew = createNewInput && createNewInput.value === 'true';
            if (hasExplicitConcept || isCreatingNew) return;

            const query = textInput.value.trim();
            if (!query) return;

            e.preventDefault();
            let items = lastFiltered;
            if (lastQuery !== query.toLowerCase()) {
                try {
                    items = await loadSuggestions(query);
                } catch {
                    items = [];
                }
            }

            const exactMatches = items.filter(d => d.exactMatch);
            if (exactMatches.length >= 2) {
                renderDropdown(query, items, true);
                return;
            }
            if (exactMatches.length === 1 && conceptInput) {
                conceptInput.value = String(exactMatches[0].conceptId);
            }
            bypassCheck = true;
            form.requestSubmit();
        });
    }
}

function handleTagManagerClick(e) {
    const target = e.target;
    if (!target || typeof target.closest !== 'function') return;

    const addTagBtn = target.closest('[data-add-tag]');
    if (addTagBtn) {
        TagManager.addFromInput();
        return;
    }

    // サジェスト欄外クリック時に閉じる
    const mainSuggestions = document.getElementById('tagSuggestions');
    if (mainSuggestions && !target.closest('#tagSuggestions') && !target.closest('#tagInput') && !target.closest('[data-add-tag]')) {
        mainSuggestions.innerHTML = '';
        mainSuggestions.style.display = 'none';
    }

    document.querySelectorAll('[data-tag-autocomplete]').forEach(function (form) {
        if (!form.contains(target)) {
            const box = form.querySelector('.tag-autocomplete-suggestions');
            if (box) {
                box.innerHTML = '';
                box.style.display = 'none';
            }
        }
    });
}

export function initTagManager() {
    const tagInput = document.getElementById('tagInput');
    if (tagInput) {
        let initialTags = [];
        if (tagInput.dataset.initialTags) {
            try {
                initialTags = JSON.parse(tagInput.dataset.initialTags);
            } catch (e) {
                console.error('Failed to parse initial tags:', e);
            }
        }
        TagManager.init(initialTags);
    }

    document.querySelectorAll('[data-tag-autocomplete]').forEach(setupSingleAutocompleteForm);
    document.addEventListener('click', handleTagManagerClick);
}
