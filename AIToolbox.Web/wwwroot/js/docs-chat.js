// Document Q&A chat. One script for both hosts:
//  - mode "cookie": the /DocsChat web page; calls /DocsChat/api with the sign-in cookie plus the X-DocsChat header.
//  - mode "bearer": the /embed/docs-chat panel inside the AI Toolbox extension; calls /api/docs with the Entra token the
//    extension posts to it. Tokens are accepted only from the configured parent origin.
// Answer HTML is rendered on the server (Markdig, raw HTML disabled, link schemes allow-listed); everything else is built with
// DOM APIs, never innerHTML.
(function () {
    'use strict';

    var root = document.querySelector('[data-docs-chat]');
    if (!root) return;

    var mode = root.getAttribute('data-mode');
    var apiBase = root.getAttribute('data-api-base');
    var parentOrigin = root.getAttribute('data-parent-origin') || '';
    var initialKb = root.getAttribute('data-initial-kb') || '';

    var el = {
        pickerRow: root.querySelector('[data-kb-picker-row]'),
        picker: root.querySelector('[data-kb-picker]'),
        title: root.querySelector('[data-kb-title]'),
        reset: root.querySelector('[data-reset]'),
        notice: root.querySelector('[data-notice]'),
        transcript: root.querySelector('[data-transcript]'),
        intro: root.querySelector('[data-intro]'),
        status: root.querySelector('[data-status]'),
        form: root.querySelector('[data-compose]'),
        input: root.querySelector('[data-input]'),
        send: root.querySelector('[data-send]')
    };

    var state = { token: null, clientVersion: null, kbs: [], kbKey: null, busy: false, tokenWaiters: [] };

    // ---- Talking to the server ----

    function headers(json) {
        var h = {};
        if (json) h['Content-Type'] = 'application/json';
        if (mode === 'bearer') {
            if (state.token) h['Authorization'] = 'Bearer ' + state.token;
        } else {
            h['X-DocsChat'] = '1';
        }
        return h;
    }

    function waitForToken() {
        if (state.token) return Promise.resolve();
        return new Promise(function (resolve) { state.tokenWaiters.push(resolve); });
    }

    function requestNewToken() {
        state.token = null;
        if (window.parent !== window && parentOrigin) {
            window.parent.postMessage({ type: 'aitb-docs-token-expired' }, parentOrigin);
        }
        return waitForToken();
    }

    function call(path, body, retried) {
        var ready = mode === 'bearer' ? waitForToken() : Promise.resolve();
        return ready.then(function () {
            return fetch(apiBase + path, {
                method: body === undefined ? 'GET' : 'POST',
                headers: headers(body !== undefined),
                body: body === undefined ? undefined : JSON.stringify(body),
                credentials: mode === 'cookie' ? 'same-origin' : 'omit'
            });
        }).then(function (response) {
            if (response.status === 401 && mode === 'bearer' && !retried) {
                return requestNewToken().then(function () { return call(path, body, true); });
            }
            return response;
        });
    }

    // ---- Knowledge bases ----

    function loadKnowledgeBases() {
        return call('/knowledge-bases').then(function (response) {
            if (!response.ok) throw new Error('status ' + response.status);
            return response.json();
        }).then(function (kbs) {
            state.kbs = kbs || [];
            if (state.kbs.length === 0) {
                showNotice('You don\'t have access to any document library yet. Ask an administrator to grant you access in AI Toolbox.');
                return;
            }

            el.picker.textContent = '';
            state.kbs.forEach(function (kb) {
                var option = document.createElement('option');
                option.value = kb.kbKey;
                option.textContent = kb.displayName;
                el.picker.appendChild(option);
            });
            el.pickerRow.hidden = state.kbs.length < 2;

            var start = state.kbs.filter(function (kb) { return kb.kbKey === initialKb; })[0] || state.kbs[0];
            selectKb(start.kbKey);
        }).catch(function () {
            showNotice('Couldn\'t load your document libraries. Check that you are signed in, then reload.');
        });
    }

    function selectKb(kbKey) {
        state.kbKey = kbKey;
        el.picker.value = kbKey;
        var kb = state.kbs.filter(function (k) { return k.kbKey === kbKey; })[0];
        el.title.textContent = kb ? kb.displayName : 'Document Q&A';
        clearTranscript();
        setEnabled(true);
        loadHistory();
    }

    function loadHistory() {
        call('/history', { kbKey: state.kbKey }).then(function (response) {
            return response.ok ? response.json() : { messages: [] };
        }).then(function (data) {
            (data.messages || []).forEach(function (m) {
                if (m.role === 'user') addUser(m.text);
                else if (m.role === 'assistant') addAssistant({ messageHtml: m.html, sources: [] }, true);
            });
        }).catch(function () { /* history is a convenience; a failure just starts empty */ });
    }

    // ---- Asking ----

    function ask(question) {
        if (state.busy || !state.kbKey) return;
        state.busy = true;
        setEnabled(false);
        addUser(question);
        setStatus('Searching the documents…');

        call('/ask', { kbKey: state.kbKey, message: question, clientVersion: state.clientVersion }).then(function (response) {
            if (!response.body) throw new Error('No response body');
            return readEvents(response.body.getReader());
        }).catch(function () {
            addError('Couldn\'t reach the server. Please try again.', null);
        }).then(function () {
            state.busy = false;
            setStatus(null);
            setEnabled(true);
            el.input.focus();
        });
    }

    function readEvents(reader) {
        var decoder = new TextDecoder();
        var buffer = '';
        var finished = false;

        function handle(line) {
            if (!line.trim()) return;
            var event;
            try { event = JSON.parse(line); } catch (e) { return; }
            if (event.type === 'toolStep') setStatus(event.description || 'Searching…');
            else if (event.type === 'conversationReset') showNotice(event.message);
            else if (event.type === 'complete') { finished = true; addAssistant(event, false); }
            else if (event.type === 'error') { finished = true; addError(event.message, event.turnId); }
        }

        function pump() {
            return reader.read().then(function (chunk) {
                if (chunk.done) {
                    handle(buffer);
                    if (!finished) addError('The answer was cut off. Please try again.', null);
                    return;
                }
                buffer += decoder.decode(chunk.value, { stream: true });
                var lines = buffer.split('\n');
                buffer = lines.pop();
                lines.forEach(handle);
                return pump();
            });
        }

        return pump();
    }

    // ---- Rendering ----

    function clearTranscript() {
        el.transcript.textContent = '';
        el.transcript.appendChild(el.intro);
        el.intro.hidden = false;
        el.notice.hidden = true;
    }

    function addUser(text) {
        el.intro.hidden = true;
        var bubble = document.createElement('div');
        bubble.className = 'docs-msg docs-msg-user';
        bubble.textContent = text;
        el.transcript.appendChild(bubble);
        scroll();
    }

    function addAssistant(event, fromHistory) {
        el.intro.hidden = true;
        var bubble = document.createElement('div');
        bubble.className = 'docs-msg docs-msg-assistant';
        if (event.outcome === 'NotFound' || event.outcome === 'ValidatorReplaced') bubble.classList.add('docs-msg-notfound');

        var body = document.createElement('div');
        body.className = 'docs-msg-body';
        // Server-rendered and sanitized (see the comment at the top of this file).
        body.innerHTML = event.messageHtml || '';
        body.querySelectorAll('a').forEach(function (a) { a.target = '_blank'; a.rel = 'noopener noreferrer'; });
        bubble.appendChild(body);

        if (event.sources && event.sources.length) bubble.appendChild(renderSources(event.sources));
        if (!fromHistory && event.turnId) bubble.appendChild(renderFooter(event.turnId));

        el.transcript.appendChild(bubble);
        scroll();
    }

    function renderSources(sources) {
        var box = document.createElement('div');
        box.className = 'docs-sources';
        var heading = document.createElement('div');
        heading.className = 'docs-sources-heading';
        heading.textContent = 'Sources';
        box.appendChild(heading);

        var list = document.createElement('ol');
        sources.forEach(function (s) {
            var item = document.createElement('li');
            item.value = s.number;
            var pages = s.pageStart === s.pageEnd ? 'p. ' + s.pageStart : 'pp. ' + s.pageStart + '–' + s.pageEnd;
            if (s.url) {
                var link = document.createElement('a');
                link.href = s.url;
                link.target = '_blank';
                link.rel = 'noopener noreferrer';
                link.textContent = s.title;
                item.appendChild(link);
            } else {
                item.appendChild(document.createTextNode(s.title));
            }
            var meta = document.createElement('span');
            meta.className = 'docs-source-meta';
            meta.textContent = ' — ' + pages + (s.section ? ' · ' + s.section : '') + (s.title !== s.fileName ? ' · ' + s.fileName : '');
            item.appendChild(meta);
            list.appendChild(item);
        });
        box.appendChild(list);
        return box;
    }

    function renderFooter(turnId) {
        var footer = document.createElement('div');
        footer.className = 'docs-msg-footer';

        var up = feedbackButton('👍', 'Helpful', 1, turnId, footer);
        var down = feedbackButton('👎', 'Not helpful or wrong', -1, turnId, footer);
        footer.appendChild(up);
        footer.appendChild(down);

        var ref = document.createElement('span');
        ref.className = 'docs-msg-ref';
        ref.textContent = 'Ref ' + turnId.substring(0, 8);
        ref.title = 'Reference for support: ' + turnId;
        footer.appendChild(ref);
        return footer;
    }

    function feedbackButton(symbol, label, value, turnId, footer) {
        var button = document.createElement('button');
        button.type = 'button';
        button.className = 'docs-feedback';
        button.textContent = symbol;
        button.title = label;
        button.setAttribute('aria-label', label);
        function submit(comment) {
            call('/feedback', { turnId: turnId, value: value, comment: comment || null }).then(function (response) {
                footer.querySelectorAll('.docs-feedback').forEach(function (b) { b.disabled = true; });
                button.classList.add('docs-feedback-chosen');
                if (!response.ok) button.title = 'Feedback could not be saved';
            });
        }

        button.addEventListener('click', function () {
            if (value > 0) { submit(null); return; }

            // A thumbs-down asks what was wrong, inline: browsers block prompt() inside a cross-origin frame such as the extension panel.
            if (footer.nextSibling && footer.nextSibling.classList && footer.nextSibling.classList.contains('docs-feedback-form')) return;
            var form = document.createElement('div');
            form.className = 'docs-feedback-form';
            var text = document.createElement('textarea');
            text.rows = 2;
            text.maxLength = 2000;
            text.placeholder = 'What was wrong or missing? (optional, but it helps us fix it)';
            var send = document.createElement('button');
            send.type = 'button';
            send.textContent = 'Send';
            send.addEventListener('click', function () { submit(text.value.trim()); form.remove(); });
            form.appendChild(text);
            form.appendChild(send);
            footer.parentNode.insertBefore(form, footer.nextSibling);
            text.focus();
        });
        return button;
    }

    function addError(message, turnId) {
        var bubble = document.createElement('div');
        bubble.className = 'docs-msg docs-msg-error';
        bubble.textContent = message || 'Something went wrong.';
        if (turnId) {
            var ref = document.createElement('div');
            ref.className = 'docs-msg-ref';
            ref.textContent = 'Reference: ' + turnId;
            bubble.appendChild(ref);
        }
        el.transcript.appendChild(bubble);
        scroll();
    }

    function showNotice(text) {
        el.notice.textContent = text;
        el.notice.hidden = !text;
    }

    function setStatus(text) {
        el.status.textContent = text || '';
        el.status.hidden = !text;
    }

    function setEnabled(enabled) {
        el.input.disabled = !enabled || !state.kbKey;
        el.send.disabled = !enabled || !state.kbKey;
    }

    function scroll() {
        el.transcript.scrollTop = el.transcript.scrollHeight;
    }

    // ---- Wiring ----

    el.form.addEventListener('submit', function (e) {
        e.preventDefault();
        var question = el.input.value.trim();
        if (!question) return;
        el.input.value = '';
        ask(question);
    });

    el.input.addEventListener('keydown', function (e) {
        if (e.key === 'Enter' && !e.shiftKey) {
            e.preventDefault();
            el.form.requestSubmit();
        }
    });

    el.picker.addEventListener('change', function () { selectKb(el.picker.value); });

    el.reset.addEventListener('click', function () {
        if (!state.kbKey || state.busy) return;
        call('/reset', { kbKey: state.kbKey }).then(function () { clearTranscript(); });
    });

    if (mode === 'bearer') {
        window.addEventListener('message', function (event) {
            if (event.origin !== parentOrigin || !event.data || event.data.type !== 'aitb-docs-token') return;
            if (typeof event.data.token !== 'string' || !event.data.token) return;
            state.token = event.data.token;
            state.clientVersion = typeof event.data.clientVersion === 'string' ? event.data.clientVersion.substring(0, 40) : null;
            var waiters = state.tokenWaiters;
            state.tokenWaiters = [];
            waiters.forEach(function (resolve) { resolve(); });
        });
        if (window.parent !== window && parentOrigin) {
            window.parent.postMessage({ type: 'aitb-docs-ready' }, parentOrigin);
        }
    }

    loadKnowledgeBases();
})();
