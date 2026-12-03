/*
 * GanlanSetup default UI.
 *
 * The stub (C#, WebView2) sends state, progress and log lines with postMessage; this page shows them and
 * posts the user's choices back. Full protocol: docs/format.md, section 5.
 *   page → stub: ready, browse, checkDir, install, uninstall, launch, openFolder, openLog, copy, openUrl, drag, minimize, close
 *   stub → page: init, dir, progress, log, done, closeRequest
 * All text comes from init.strings (named placeholders, {app} is always available); missing keys fall back
 * to the built-in English table below, then to the key itself.
 *
 * Without a stub (browser preview) the page runs in demo mode: it fetches demo-init.json (same shape as init,
 * served by `ganlan-setup preview`) or uses a built-in "Hello App" example, and fakes progress.
 * Query parameters: step, mode=uninstall, lang, upgrade=1, running=1, fail=1, sandbox=1, preset, theme,
 * freeze=1 (install step jumps straight to a fixed state: 62 %, or the error at 55 % with fail=1), noanim=1.
 */
(function () {
    'use strict';

    // Built-in English: fallback for keys missing from init.strings (keep in sync with i18n/en.ui.json).
    const BUILTIN_EN = {
        'brand.setup': 'Setup', 'brand.uninstall': 'Uninstall',
        'step.welcome': 'Welcome', 'step.license': 'License', 'step.location': 'Location', 'step.install': 'Install',
        'step.finish': 'Finish', 'step.confirm': 'Confirm', 'step.uninstall': 'Uninstall',
        'welcome.title': 'Install {app}',
        'welcome.sub': 'Version {version}',
        'welcome.subPublisher': 'Version {version} · {publisher}',
        'welcome.text': 'Welcome to {app}. This wizard will install {app} {version} on this computer.',
        'note.upgrade': '{old} is installed and will be updated to {new}. Your settings and data are kept.',
        'note.reinstall': '{old} is installed and the same version will be reinstalled. Your settings and data are kept.',
        'note.newer': 'The installed version {old} is newer than this installer ({new}). Continuing installs the older version.',
        'note.running': '{app} is running and will be closed during setup.',
        'note.runningUninstall': '{app} is running and will be closed before uninstalling.',
        'note.sandbox': 'Test mode: registry entries and shortcuts go to {dir}. Nothing else on this PC is changed.',
        'license.title': 'License agreement',
        'license.hint': 'Please read the license agreement of {app} before installing.',
        'license.agree': 'I have read and accept the license agreement above',
        'license.thirdParty': 'This installer uses the Microsoft Edge WebView2 SDK. Its license and notices follow:',
        'location.title': 'Install location',
        'location.hintNew': 'Choose the folder to install {app} in',
        'location.hintLocked': 'Updates go to the existing location, where your settings and data are',
        'location.hintFixed': '{app} will be installed in this folder',
        'location.browse': 'Browse…',
        'location.required': '{size} needed',
        'location.free': '{size} free',
        'location.noSpace': 'Not enough disk space',
        'location.existing': '{app} is already installed here and will be updated',
        'dir.empty': 'Enter an install location',
        'dir.relative': 'Enter a full path, for example C:\\Program Files\\{app}',
        'dir.invalid': 'The path contains characters that cannot be used',
        'dir.root': 'Choose a folder, not the root of a drive',
        'dir.system': 'Cannot install into the Windows system folder',
        'dir.file': 'This is a file, not a folder',
        'shortcuts.desktop': 'Create a desktop shortcut',
        'shortcuts.startMenu': 'Create a Start menu shortcut',
        'install.log': 'Setup log', 'uninstall.log': 'Uninstall log', 'install.lines': '{n} lines',
        'phase.start': 'Preparing…',
        'phase.verify': 'Checking the installer…',
        'phase.close': 'Closing {app}…',
        'phase.extract': 'Extracting files {done} / {total}',
        'phase.remove': 'Removing files {done} / {total}',
        'phase.hook': 'Running setup tasks…',
        'phase.finish': 'Finishing up…',
        'phase.installDone': 'Installed', 'phase.uninstallDone': 'Uninstalled', 'phase.failed': 'Not completed',
        'done.title': '{app} is installed',
        'done.titleUpgrade': 'Updated to {version}',
        'done.text': 'Installed in {dir}\nOpen it from the desktop or the Start menu.',
        'done.textDesktop': 'Installed in {dir}\nOpen it from the desktop shortcut.',
        'done.textStartMenu': 'Installed in {dir}\nOpen it from the Start menu.',
        'done.textPlain': 'Installed in {dir}',
        'done.launch': 'Launch {app} now',
        'done.openFolder': 'Open install folder',
        'done.openLog': 'View log',
        'done.uTitle': '{app} is uninstalled',
        'done.uText': 'It has been removed from this PC.',
        'done.uKept': 'Your data is kept in {dir}\nIt will be used again if you reinstall. Delete the folder yourself if you no longer need it.',
        'confirm.title': 'Uninstall {app} {version}',
        'confirm.hint': '{app} will be removed from this location',
        'confirm.removeData': 'Also delete my data',
        'confirm.removeHint': 'Settings and other files {app} saved in its folder. If unchecked they stay where they are and are used again after reinstalling.',
        'confirm.found': 'Found: {items}',
        'list.sep': ', ',
        'btn.back': 'Back', 'btn.next': 'Next', 'btn.install': 'Install', 'btn.update': 'Update', 'btn.uninstall': 'Uninstall',
        'btn.finish': 'Finish', 'btn.retry': 'Retry', 'btn.copyLog': 'Copy log', 'btn.copied': 'Copied',
        'footer.sandbox': 'Test mode',
        'close.titleInstall': 'Quit setup?',
        'close.textInstall': '{app} is not installed yet. You can run setup again later.',
        'close.titleUninstall': 'Quit uninstall?',
        'close.textUninstall': 'Nothing has been removed yet.',
        'close.quit': 'Quit', 'close.stay': 'Continue',
        'window.minimize': 'Minimize', 'window.close': 'Close',
    };

    const PRESETS = ['green', 'blue', 'violet', 'rose', 'amber', 'slate'];
    const VIDEO_EXT = ['mp4', 'webm', 'ogv', 'ogg', 'mov', 'm4v'];
    const INFO_SVG = '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><circle cx="12" cy="12" r="10"/><path d="M12 16v-4M12 8h.01"/></svg>';
    const WARN_SVG = '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="m21.73 18-8-14a2 2 0 0 0-3.48 0l-8 14A2 2 0 0 0 4 21h16a2 2 0 0 0 1.73-3Z"/><path d="M12 9v4M12 17h.01"/></svg>';

    const host = window.chrome && window.chrome.webview ? window.chrome.webview : null;
    const params = new URLSearchParams(location.search);
    const $ = (id) => document.getElementById(id);

    const state = {
        lang: 'en',
        strings: {},
        info: null,
        steps: [],
        step: null,
        busy: false,
        finished: false,
        failed: false,
        result: null,
        dir: null,
        logLines: 0,
        licenseLoaded: false,
        shortcutsChosen: { desktop: false, startMenu: false },
    };

    // ---------------- Text ----------------

    function appName() {
        const info = state.info;
        return state.strings['app.name'] || (info && info.app && info.app.name) || 'App';
    }

    function t(key, vars) {
        let text = state.strings[key] != null ? state.strings[key] : (BUILTIN_EN[key] != null ? BUILTIN_EN[key] : key);
        const all = Object.assign({ app: appName() }, vars || {});
        return String(text).replace(/\{(\w+)\}/g, (m, name) => (all[name] != null ? all[name] : m));
    }

    function normalizeLang(lang) {
        if (!lang) return null;
        const l = String(lang).toLowerCase();
        if (l.startsWith('zh')) return 'zh-CN';
        if (l.startsWith('ja')) return 'ja';
        if (l.startsWith('ko')) return 'ko';
        if (l.startsWith('en')) return 'en';
        return String(lang);
    }

    function applyStaticText() {
        document.documentElement.lang = state.lang;
        document.querySelectorAll('[data-i18n]').forEach((el) => {
            el.textContent = t(el.dataset.i18n);
        });
        document.querySelectorAll('.setup-win-btn').forEach((el) => {
            const label = t('window.' + el.dataset.action);
            el.title = label;
            el.setAttribute('aria-label', label);
        });
    }

    function formatSize(bytes) {
        if (!(bytes >= 0)) return '';
        if (bytes >= 1024 ** 3) return (bytes / 1024 ** 3).toFixed(1) + ' GB';
        if (bytes >= 1024 ** 2) return Math.max(1, Math.round(bytes / 1024 ** 2)) + ' MB';
        return Math.max(1, Math.round(bytes / 1024)) + ' KB';
    }

    // ---------------- Theme: mode + preset + free overrides ----------------

    let darkQuery = null;

    function applyTheme(theme) {
        theme = theme || {};
        const root = document.documentElement;
        const preset = PRESETS.includes(theme.preset) ? theme.preset : 'green';
        root.dataset.preset = preset;
        const mode = theme.mode === 'dark' || theme.mode === 'auto' ? theme.mode : 'light';
        const resolve = () => {
            const dark = mode === 'dark' || (mode === 'auto' && darkQuery && darkQuery.matches);
            root.dataset.theme = dark ? 'dark' : 'light';
            applyColors(theme.colors || {}, dark);
        };
        if (mode === 'auto' && window.matchMedia) {
            if (!darkQuery) {
                darkQuery = window.matchMedia('(prefers-color-scheme: dark)');
                darkQuery.addEventListener('change', () => applyTheme(state.info && state.info.ui && state.info.ui.theme));
            }
        }
        resolve();
    }

    // colors: { "accent": "#0F766E", "bg": "#FFFFFF", ..., "dark": { "accent": "#5EEAD4" } } → --accent, --bg, ...
    // Variables: bg surface surface-2 text text-2 text-3 border border-strong accent on-accent accent-hover
    // accent-soft accent-text accent-track danger on-danger danger-soft warn warn-soft radius radius-lg font font-mono
    const COLOR_ALIASES = { background: 'bg', foreground: 'text', primary: 'accent' };
    let appliedColors = [];
    function applyColors(colors, dark) {
        const root = document.documentElement;
        appliedColors.forEach((name) => root.style.removeProperty(name));
        appliedColors = [];
        const set = (obj) => Object.keys(obj || {}).forEach((key) => {
            const value = obj[key];
            if (key === 'dark' || key === 'light' || typeof value !== 'string' || !/^[\w-]+$/.test(key)) return;
            const bare = key.replace(/^--/, '');
            const name = '--' + (COLOR_ALIASES[bare] || bare);
            root.style.setProperty(name, value);
            appliedColors.push(name);
        });
        set(colors);
        set(dark ? colors.dark : colors.light);
    }

    // ---------------- Talking to the stub ----------------

    function send(type, data) {
        const message = Object.assign({ type }, data || {});
        if (host) host.postMessage(message);
        else Demo.receive(message);
    }

    function onHostMessage(message) {
        if (!message || !message.type) return;
        switch (message.type) {
            case 'init': applyInit(message); break;
            case 'dir': applyDir(message); break;
            case 'progress': setProgress(message); break;
            case 'log': appendLog(message.lines || []); break;
            case 'done': onDone(message); break;
            case 'closeRequest': requestClose(); break;
        }
    }

    // Custom animations can follow the progress through these events on #install-animation.
    function animationEvent(name, detail) {
        const slot = $('install-animation');
        if (slot) slot.dispatchEvent(new CustomEvent(name, { detail: detail || {}, bubbles: true }));
    }

    // ---------------- State ----------------

    function uiConf() {
        return (state.info && state.info.ui) || {};
    }

    function applyInit(info) {
        info.ui = info.ui || {};
        info.app = info.app || {};
        state.info = info;
        state.lang = normalizeLang(info.lang) || 'en';
        state.strings = info.strings || {};
        const uninstall = info.mode === 'uninstall';
        state.steps = uninstall
            ? ['confirm', 'install', 'finish']
            : ['welcome'].concat(info.ui.license ? ['license'] : [], ['location', 'install', 'finish']);
        document.body.classList.toggle('mode-uninstall', uninstall);
        document.documentElement.classList.toggle('frame-region', info.frame === 'region');
        applyTheme(info.ui.theme);
        state.dir = info.dir;
        const locked = !!info.dirLocked || info.allowChangeDir === false;
        $('install-dir').value = info.dir || '';
        $('install-dir').readOnly = locked;
        $('browse-btn').hidden = locked;
        $('opt-desktop').checked = info.desktop !== false;
        $('opt-startmenu').checked = info.startMenu !== false;
        $('desktop-row').hidden = info.offerDesktop === false;
        $('startmenu-row').hidden = info.offerStartMenu === false;
        $('shortcut-options').hidden = info.offerDesktop === false && info.offerStartMenu === false;
        $('opt-remove-data').checked = false;
        $('opt-launch').checked = true;
        applyStaticText();
        renderImages();
        renderAll();

        let start = params.get('step');
        if (host || !state.steps.includes(start)) start = state.steps[0];
        if (!host && start === 'install') return startWork();
        if (!host && start === 'finish') {
            state.shortcutsChosen = { desktop: $('opt-desktop').checked && info.offerDesktop !== false, startMenu: $('opt-startmenu').checked && info.offerStartMenu !== false };
            return onDone({ ok: true, dir: info.dir, leftover: uninstall ? info.dir : null }, true);
        }
        goTo(start);
    }

    function applyDir(info) {
        if (!state.info) return;
        Object.assign(state.info, info);
        state.dir = info.dir;
        const input = $('install-dir');
        if (document.activeElement !== input || input.value === '') input.value = info.dir || '';
        renderDirInfo();
        updateFooter();
    }

    function dirProblem() {
        const info = state.info;
        if (!info || info.mode === 'uninstall') return null;
        if (info.dirError) return t('dir.' + info.dirError);
        const required = info.requiredBytes || 0;
        if (info.freeBytes >= 0 && info.freeBytes < required && !info.existing) return t('location.noSpace');
        return null;
    }

    // ---------------- Images: icon, hero, animation ----------------

    function setImage(img, src, onMissing) {
        if (!src) {
            img.hidden = true;
            img.removeAttribute('src');
            if (onMissing) onMissing();
            return;
        }
        img.onerror = () => {
            img.hidden = true;
            if (onMissing) onMissing();
        };
        img.src = src;
        img.hidden = false;
    }

    function mediaElement(src, className) {
        const ext = (String(src).split(/[?#]/)[0].split('.').pop() || '').toLowerCase();
        let el;
        if (VIDEO_EXT.includes(ext)) {
            el = document.createElement('video');
            el.autoplay = true;
            el.loop = true;
            el.muted = true;
            el.playsInline = true;
            el.setAttribute('playsinline', '');
            el.setAttribute('muted', '');
        } else {
            el = document.createElement('img');
            el.alt = '';
            el.decoding = 'async';
        }
        if (className) el.className = className;
        el.src = src;
        return el;
    }

    function renderImages() {
        const ui = uiConf();
        setImage($('welcome-icon'), ui.icon);
        setImage($('confirm-icon'), ui.icon);
        $('welcome-hero-section').hidden = !ui.hero;
        setImage($('welcome-hero'), ui.hero, () => { $('welcome-hero-section').hidden = true; });

        // animation slot: configured animation → else the icon floating → else collapse the slot
        const slot = $('install-animation');
        slot.textContent = '';
        const uninstall = state.info.mode === 'uninstall';
        const src = (uninstall && ui.uninstallAnimation) || ui.animation;
        const collapse = () => {
            slot.textContent = '';
            $('anim-section').hidden = true;
        };
        $('anim-section').hidden = false;
        if (src) {
            const el = mediaElement(src, 'setup-anim-media');
            el.addEventListener('error', () => {
                if (ui.icon) {
                    slot.textContent = '';
                    slot.appendChild(mediaElement(ui.icon, 'setup-anim-icon'));
                } else collapse();
            });
            slot.appendChild(el);
        } else if (ui.icon) {
            const icon = mediaElement(ui.icon, 'setup-anim-icon');
            icon.addEventListener('error', collapse);
            slot.appendChild(icon);
        } else {
            collapse();
        }
    }

    // restart GIFs / videos when work starts
    function restartAnimation() {
        document.querySelectorAll('#install-animation img').forEach((img) => { img.src = img.getAttribute('src'); });
        document.querySelectorAll('#install-animation video').forEach((video) => {
            try { video.currentTime = 0; video.play().catch(() => {}); } catch (e) { /* ignore */ }
        });
    }

    // ---------------- Rendering ----------------

    function renderAll() {
        const info = state.info;
        const uninstall = info.mode === 'uninstall';
        $('brand-name').textContent = appName();
        $('brand-sub').textContent = t(uninstall ? 'brand.uninstall' : 'brand.setup');
        document.title = appName() + ' · ' + t(uninstall ? 'brand.uninstall' : 'brand.setup');
        $('log-title').textContent = t(uninstall ? 'uninstall.log' : 'install.log');
        $('launch-text').textContent = t('done.launch');
        renderSteps();
        renderWelcome();
        renderLicense();
        renderDirInfo();
        renderConfirm();
    }

    // footer step dots: the current one stretches into an accent bar, passed ones are tinted
    function renderSteps() {
        const bar = $('steps');
        if (bar.children.length !== state.steps.length) {
            bar.textContent = '';
            state.steps.forEach(() => {
                const dot = document.createElement('span');
                dot.className = 'setup-step';
                bar.appendChild(dot);
            });
        }
        const current = state.steps.indexOf(state.step);
        Array.from(bar.children).forEach((dot, index) => {
            const step = state.steps[index];
            dot.classList.toggle('active', index === current);
            dot.classList.toggle('done', index < current || (state.finished && index === current));
            dot.title = state.info && state.info.mode === 'uninstall' && step === 'install' ? t('step.uninstall') : t('step.' + step);
        });
        bar.setAttribute('aria-label', current >= 0 ? (current + 1) + ' / ' + state.steps.length : '');
    }

    function note(kind, text) {
        const el = document.createElement('div');
        el.className = 'setup-note ' + kind;
        el.innerHTML = kind === 'warn' ? WARN_SVG : INFO_SVG;
        const span = document.createElement('span');
        span.textContent = text;
        el.appendChild(span);
        return el;
    }

    function sandboxDir() {
        const info = state.info;
        return info.sandboxDir || info.installedDir || info.dir || '';
    }

    function renderWelcome() {
        const info = state.info;
        const box = $('welcome-notes');
        box.textContent = '';
        if (info.mode === 'uninstall') return;
        const publisher = info.app.publisher;
        $('welcome-title').textContent = t('welcome.title');
        $('welcome-sub').textContent = t(publisher ? 'welcome.subPublisher' : 'welcome.sub', { version: info.version || info.app.version || '', publisher: publisher || '' });
        $('welcome-text').textContent = t('welcome.text', { version: info.version || info.app.version || '' });
        if (info.sandbox) box.appendChild(note('info', t('note.sandbox', { dir: sandboxDir() })));
        if (info.upgrade && info.installedVersion) {
            if (info.newer) box.appendChild(note('warn', t('note.newer', { old: info.installedVersion, new: info.version })));
            else if (info.installedVersion === info.version) box.appendChild(note('info', t('note.reinstall', { old: info.installedVersion })));
            else box.appendChild(note('info', t('note.upgrade', { old: info.installedVersion, new: info.version })));
        }
        if (info.running) box.appendChild(note('warn', t('note.running')));
    }

    function renderLicense() {
        if (state.licenseLoaded || !uiConf().license) return;
        state.licenseLoaded = true;
        const files = ['license.txt', 'third_party/WebView2-LICENSE.txt', 'third_party/WebView2-NOTICE.txt'];
        Promise.all(files.map((f) => fetch(f).then((r) => (r.ok ? r.text() : '')).catch(() => ''))).then(([main, wv, notice]) => {
            let text = main.replace(/^\uFEFF/, '').trim();
            if (wv || notice) {
                text += '\n\n────────────────────────\n\n' + t('license.thirdParty') + '\n\n'
                    + [wv, notice].filter(Boolean).map((s) => s.replace(/^\uFEFF/, '').trim()).join('\n\n');
            }
            $('license-text').textContent = text;
        });
    }

    function renderDirInfo() {
        const info = state.info;
        if (!info || info.mode === 'uninstall') return;
        const hint = info.dirLocked ? 'location.hintLocked' : info.allowChangeDir === false ? 'location.hintFixed' : 'location.hintNew';
        $('location-hint').textContent = t(hint);
        const box = $('dir-info');
        box.textContent = '';
        const add = (text, cls) => {
            const el = document.createElement('span');
            el.textContent = text;
            if (cls) el.className = cls;
            box.appendChild(el);
        };
        const problem = dirProblem();
        if (problem) add(problem, 'error');
        if (!info.dirError) {
            if (info.requiredBytes > 0) add(t('location.required', { size: formatSize(info.requiredBytes) }));
            if (info.freeBytes >= 0) add(t('location.free', { size: formatSize(info.freeBytes) }));
            if (info.existing && !info.dirLocked) add(t('location.existing'), 'warn');
        }
    }

    function renderConfirm() {
        const info = state.info;
        if (info.mode !== 'uninstall') return;
        $('confirm-title').textContent = t('confirm.title', { version: info.version || '' }).replace(/\s+$/, '');
        $('confirm-hint').textContent = t('confirm.hint');
        $('uninstall-dir').textContent = info.dir || '';
        const notes = $('confirm-notes');
        notes.textContent = '';
        if (info.sandbox) notes.appendChild(note('info', t('note.sandbox', { dir: sandboxDir() })));
        if (info.running) notes.appendChild(note('warn', t('note.runningUninstall')));
        let hint = t('confirm.removeHint');
        const found = (info.keep || []).filter(Boolean).map(String);
        if (found.length) hint += '\n' + t('confirm.found', { items: found.join(t('list.sep')) });
        $('remove-data-hint').textContent = hint;
    }

    // ---------------- Navigation ----------------

    function goTo(step) {
        state.step = step;
        document.querySelectorAll('.setup-main .app-page').forEach((page) => {
            page.hidden = page.dataset.step !== step;
        });
        $('setup-main').scrollTop = 0;
        renderSteps();
        updateFooter();
        if (step === 'location' && !$('install-dir').readOnly) setTimeout(() => $('install-dir').focus({ preventScroll: true }), 50);
    }

    function prevStep(step) {
        const i = state.steps.indexOf(step);
        return i > 0 ? state.steps[i - 1] : null;
    }

    function nextStep(step) {
        const i = state.steps.indexOf(step);
        return i >= 0 && i + 1 < state.steps.length ? state.steps[i + 1] : null;
    }

    function updateFooter() {
        const info = state.info;
        if (!info) return;
        const back = $('back-btn');
        const next = $('next-btn');
        const uninstall = info.mode === 'uninstall';
        let backLabel = null;
        let nextLabel = null;
        let nextDisabled = false;
        let danger = false;

        switch (state.step) {
            case 'welcome':
                nextLabel = t('btn.next');
                break;
            case 'license':
                backLabel = t('btn.back');
                nextLabel = t('btn.next');
                nextDisabled = !$('license-agree').checked;
                break;
            case 'location':
                backLabel = t('btn.back');
                nextLabel = t(info.upgrade || info.existing ? 'btn.update' : 'btn.install');
                nextDisabled = !!dirProblem() || !$('install-dir').value.trim();
                break;
            case 'confirm':
                nextLabel = t('btn.uninstall');
                danger = true;
                break;
            case 'install':
                if (state.failed) {
                    backLabel = t('btn.copyLog');
                    nextLabel = t('btn.retry');
                } else {
                    nextLabel = t(uninstall ? 'btn.uninstall' : (info.upgrade || info.existing ? 'btn.update' : 'btn.install'));
                    nextDisabled = true;
                }
                danger = uninstall;
                break;
            case 'finish':
                nextLabel = t('btn.finish');
                break;
        }
        back.hidden = !backLabel;
        back.textContent = backLabel || '';
        next.textContent = nextLabel || '';
        next.disabled = nextDisabled;
        next.classList.toggle('danger', danger);
        $('footer-note').textContent = info.sandbox ? t('footer.sandbox') : '';
    }

    function onNext() {
        if ($('next-btn').disabled) return;
        switch (state.step) {
            case 'welcome':
            case 'license':
                return goTo(nextStep(state.step));
            case 'location':
            case 'confirm':
            case 'install':
                return startWork();
            case 'finish':
                if (state.info.mode !== 'uninstall' && state.result && state.result.ok && !$('launch-row').hidden && $('opt-launch').checked) send('launch');
                return send('close');
        }
    }

    function onBack() {
        switch (state.step) {
            case 'license':
            case 'location': {
                const prev = prevStep(state.step);
                if (prev) goTo(prev);
                return;
            }
            case 'install':
                if (state.failed) copyLog();
                return;
        }
    }

    function copyLog() {
        const text = $('logs-viewer').textContent;
        if (host) send('copy', { text });
        else if (navigator.clipboard) navigator.clipboard.writeText(text).catch(() => {});
        $('back-btn').textContent = t('btn.copied');
        setTimeout(() => updateFooter(), 1400);
    }

    // ---------------- Install / uninstall ----------------

    function startWork() {
        if (state.busy) return;
        const info = state.info;
        const uninstall = info.mode === 'uninstall';
        state.busy = true;
        state.failed = false;
        state.result = null;
        $('install-error').hidden = true;
        $('progress-bar').classList.remove('failed', 'complete');
        $('logs-viewer').textContent = '';
        state.logLines = 0;
        $('log-count').textContent = '';
        setProgress({ phase: 'start', percent: 0, done: 0, total: 0 });
        if (state.step !== 'install') goTo('install');
        else updateFooter();
        restartAnimation();
        animationEvent('setup:start', { mode: info.mode });
        if (uninstall) {
            send('uninstall', { removeData: $('opt-remove-data').checked });
        } else {
            const desktop = info.offerDesktop !== false && $('opt-desktop').checked;
            const startMenu = info.offerStartMenu !== false && $('opt-startmenu').checked;
            state.shortcutsChosen = { desktop, startMenu };
            send('install', { dir: $('install-dir').value.trim(), desktop, startMenu });
        }
    }

    let lastProgress = { phase: 'start', percent: 0, done: 0, total: 0 };

    function setStatusText() {
        const p = lastProgress;
        const uninstall = state.info && state.info.mode === 'uninstall';
        let key = 'phase.' + p.phase;
        if (p.phase === 'done') key = uninstall ? 'phase.uninstallDone' : 'phase.installDone';
        if (state.failed) key = 'phase.failed';
        $('progress-status').textContent = t(key, { done: p.done || 0, total: p.total || 0 });
    }

    function setProgress(p) {
        lastProgress = Object.assign({}, lastProgress, p);
        const percent = Math.max(0, Math.min(100, Number(lastProgress.percent) || 0));
        $('progress-fill').style.width = percent + '%';
        $('progress-percent').textContent = Math.floor(percent) + '%';
        $('progress-bar').setAttribute('aria-valuenow', String(Math.floor(percent)));
        $('progress-bar').classList.toggle('complete', percent >= 100);
        setStatusText();
        animationEvent('setup:progress', { percent, phase: lastProgress.phase });
    }

    function appendLog(lines) {
        if (!lines.length) return;
        const viewer = $('logs-viewer');
        // follow new lines only while the view is at the bottom
        const atBottom = viewer.scrollHeight - viewer.scrollTop - viewer.clientHeight < 24;
        viewer.insertAdjacentText('beforeend', (state.logLines ? '\n' : '') + lines.join('\n'));
        state.logLines += lines.length;
        $('log-count').textContent = t('install.lines', { n: state.logLines });
        if (atBottom) viewer.scrollTop = viewer.scrollHeight;
    }

    function onDone(result, immediate) {
        state.busy = false;
        state.result = result;
        if (!result.ok) {
            state.failed = true;
            const error = $('install-error');
            error.textContent = result.error || t('phase.failed');
            error.hidden = false;
            $('progress-bar').classList.add('failed');
            setStatusText();
            if (state.step !== 'install') goTo('install');
            else updateFooter();
            animationEvent('setup:error', { error: result.error || '', exitCode: result.exitCode });
            return;
        }
        state.finished = true;
        setProgress({ phase: 'done', percent: 100 });
        animationEvent('setup:done', { mode: state.info.mode });
        renderDone(result);
        // let the bar fill up before turning the page
        if (immediate) goTo('finish');
        else setTimeout(() => goTo('finish'), 450);
    }

    function renderDone(result) {
        const info = state.info;
        const uninstall = info.mode === 'uninstall';
        const dir = result.dir || state.dir || '';
        if (uninstall) {
            $('done-title').textContent = t('done.uTitle');
            $('done-text').textContent = result.leftover ? t('done.uKept', { dir: result.leftover }) : t('done.uText');
        } else {
            $('done-title').textContent = info.upgrade ? t('done.titleUpgrade', { version: info.version }) : t('done.title');
            const s = state.shortcutsChosen;
            const key = s.desktop && s.startMenu ? 'done.text' : s.desktop ? 'done.textDesktop' : s.startMenu ? 'done.textStartMenu' : 'done.textPlain';
            $('done-text').textContent = t(key, { dir });
        }
        $('open-folder-btn').hidden = uninstall && !result.leftover;
        $('open-log-btn').hidden = !host;
        $('launch-row').hidden = uninstall || (info.finish && info.finish.launch === false);
    }

    // ---------------- Closing the window ----------------

    function requestClose() {
        if (state.busy) return;
        if (state.finished || !state.info) return send('close');
        const uninstall = state.info.mode === 'uninstall';
        $('confirm-close-title').textContent = t(uninstall ? 'close.titleUninstall' : 'close.titleInstall');
        $('confirm-close-text').textContent = t(uninstall ? 'close.textUninstall' : 'close.textInstall');
        $('confirm-close').hidden = false;
        $('confirm-close-stay').focus();
    }

    function hideCloseConfirm() {
        $('confirm-close').hidden = true;
    }

    // ---------------- Demo mode (browser preview, no stub) ----------------

    const BUILTIN_DEMO = {
        type: 'init',
        mode: 'install',
        lang: 'en',
        strings: {},
        app: { id: 'HelloApp', name: 'Hello App', version: '1.2.0', publisher: 'Example Inc.', homepage: 'https://example.com', exe: 'HelloApp.exe' },
        ui: { license: true, theme: { mode: 'light', preset: 'green', colors: {} }, icon: null, hero: null, animation: null, uninstallAnimation: null },
        finish: { launch: true, launchArgs: '' },
        sandbox: false,
        sandboxDir: '',
        nativeDrag: true,
        frame: 'system',
        version: '1.2.0',
        installedVersion: null,
        installedDir: null,
        upgrade: false,
        newer: false,
        running: false,
        dir: 'C:\\Users\\you\\AppData\\Local\\Programs\\Hello App',
        dirLocked: false,
        allowChangeDir: true,
        desktop: true,
        startMenu: true,
        offerDesktop: true,
        offerStartMenu: true,
        requiredBytes: 48.6 * 1024 ** 2,
        freeBytes: 182.4 * 1024 ** 3,
        dirError: null,
        existing: false,
        keep: ['settings', 'plugins'],
    };

    const Demo = {
        timer: 0,
        base: null,
        // demo-init.json from `ganlan-setup preview` (the query string is passed on so the server may tailor it),
        // else the built-in example. Query parameters then adjust it.
        load() {
            return fetch('demo-init.json' + location.search, { cache: 'no-store' })
                .then((r) => (r.ok ? r.json() : Promise.reject(new Error(String(r.status)))))
                .catch(() => JSON.parse(JSON.stringify(BUILTIN_DEMO)))
                .then((base) => {
                    this.base = base;
                    return this.info();
                });
        },
        info() {
            const info = JSON.parse(JSON.stringify(this.base));
            info.type = 'init';
            info.app = info.app || {};
            info.ui = info.ui || {};
            info.ui.theme = Object.assign({}, info.ui.theme || {});
            const lang = normalizeLang(params.get('lang'));
            if (lang) {
                info.lang = lang;
                if (info.allStrings && info.allStrings[lang]) info.strings = info.allStrings[lang];
            }
            info.lang = info.lang || 'en';
            if (!info.strings && info.allStrings) info.strings = info.allStrings[info.lang] || info.allStrings.en || {};
            if (params.get('mode') === 'uninstall') info.mode = 'uninstall';
            const uninstall = info.mode === 'uninstall';
            info.version = info.version || info.app.version || '1.0.0';
            if (params.has('upgrade') || uninstall) {
                info.installedVersion = info.installedVersion || (uninstall ? info.version : '1.0.0');
                info.installedDir = info.installedDir || info.dir;
            }
            if (params.has('upgrade')) {
                info.upgrade = true;
                info.dirLocked = true;
                info.existing = true;
            }
            if (params.has('running')) info.running = true;
            if (params.has('sandbox')) {
                info.sandbox = true;
                info.sandboxDir = info.sandboxDir || 'C:\\Temp\\gs-sandbox';
            }
            if (params.get('preset')) info.ui.theme.preset = params.get('preset');
            if (params.get('theme')) info.ui.theme.mode = params.get('theme');
            return info;
        },
        receive(message) {
            const info = this.base ? this.info() : BUILTIN_DEMO;
            const name = (info.app && info.app.name) || 'App';
            switch (message.type) {
                case 'ready':
                    return this.load().then((init) => onHostMessage(init));
                case 'browse':
                    return setTimeout(() => onHostMessage({ type: 'dir', dir: 'D:\\Apps\\' + name, dirError: null, requiredBytes: info.requiredBytes, freeBytes: 512 * 1024 ** 3, existing: false }), 200);
                case 'checkDir': {
                    const dir = (message.dir || '').trim();
                    const error = !dir ? 'empty' : /^[a-z]:\\?$/i.test(dir) ? 'root' : /^[a-z]:\\/i.test(dir) ? null : 'relative';
                    return onHostMessage({ type: 'dir', dir: message.dir, dirError: error, requiredBytes: info.requiredBytes, freeBytes: error ? -1 : info.freeBytes, existing: false });
                }
                case 'install':
                case 'uninstall':
                    return this.run(message.type === 'uninstall', info);
                default:
                    return console.log('[demo] to stub:', message);
            }
        },
        run(uninstall, info) {
            clearInterval(this.timer);
            const total = 214;
            const fail = params.has('fail');
            const freeze = params.has('freeze');
            const name = (info.app && info.app.name) || 'App';
            const exe = (info.app && info.app.exe) || 'App.exe';
            const dir = info.dir || 'C:\\Program Files\\' + name;
            const sample = [exe, 'LICENSE.txt', 'lib\\core.dll', 'lib\\render.dll', 'lib\\network.dll', 'lib\\audio.dll',
                'lib\\plugins\\export.dll', 'resources\\app.dat', 'resources\\strings\\en.json', 'resources\\strings\\zh-CN.json',
                'resources\\strings\\ja.json', 'resources\\themes\\light.css', 'resources\\themes\\dark.css', 'assets\\icon.png',
                'assets\\fonts\\ui-regular.ttf', 'assets\\fonts\\ui-bold.ttf', 'assets\\images\\splash.png', 'assets\\sounds\\notify.wav',
                'tools\\updater.exe', 'tools\\crash-reporter.exe'];
            let cursor = 0;
            const lines = () => {
                const out = [];
                for (let i = 0; i < 4; i++) out.push((uninstall ? 'Remove ' : 'Extract ') + sample[cursor++ % sample.length]);
                return out;
            };
            const phaseAt = (percent) => (percent < 4 ? 'verify' : percent < 6 ? 'close' : percent < 90 ? (uninstall ? 'remove' : 'extract') : 'finish');
            const doneAt = (percent) => Math.max(0, Math.min(total, Math.round((percent - 6) / 84 * total)));
            const errorText = 'This file is held by "Example Viewer (viewer.exe)" and cannot be written: ' + dir + '\\lib\\core.dll\nClose it and click Retry.';
            onHostMessage({ type: 'log', lines: [uninstall ? 'Uninstall ' + name + ': ' + dir : name + ' ' + info.version + ' setup', 'Install location: ' + dir, 'Checking the installer…', 'Installer OK: ' + total + ' files, ' + formatSize(info.requiredBytes)] });

            if (freeze) {
                // fixed state for screenshots: no timers
                const percent = fail ? 55 : 62;
                const done = doneAt(percent);
                for (let d = 0; d < done; d += Math.ceil(total / 12)) onHostMessage({ type: 'log', lines: lines(d) });
                onHostMessage({ type: 'progress', phase: phaseAt(percent), percent, done, total });
                if (fail) {
                    onHostMessage({ type: 'log', lines: ['Not completed: ' + errorText.split('\n')[0]] });
                    onHostMessage({ type: 'done', ok: false, exitCode: 1, error: errorText });
                }
                return;
            }

            let percent = 0;
            this.timer = setInterval(() => {
                percent += uninstall ? 2.2 : 0.9;
                const phase = phaseAt(percent);
                const done = doneAt(percent);
                if (phase === 'extract' || phase === 'remove') onHostMessage({ type: 'log', lines: lines(done) });
                if (fail && percent > 55) {
                    clearInterval(this.timer);
                    onHostMessage({ type: 'log', lines: ['Not completed: ' + errorText.split('\n')[0]] });
                    return onHostMessage({ type: 'done', ok: false, exitCode: 1, error: errorText });
                }
                if (percent >= 100) {
                    clearInterval(this.timer);
                    onHostMessage({ type: 'log', lines: [uninstall ? 'Uninstalled' : 'Installed in 6 s'] });
                    return onHostMessage({ type: 'done', ok: true, exitCode: 0, dir, leftover: uninstall ? dir : null });
                }
                onHostMessage({ type: 'progress', phase, percent, done, total });
            }, 60);
        },
    };

    // ---------------- Start ----------------

    function bind() {
        $('next-btn').addEventListener('click', onNext);
        $('back-btn').addEventListener('click', onBack);
        $('license-agree').addEventListener('change', updateFooter);
        $('browse-btn').addEventListener('click', () => send('browse', { dir: $('install-dir').value.trim() }));
        let dirTimer = 0;
        $('install-dir').addEventListener('input', () => {
            updateFooter();
            clearTimeout(dirTimer);
            dirTimer = setTimeout(() => send('checkDir', { dir: $('install-dir').value }), 250);
        });
        $('install-dir').addEventListener('keydown', (e) => {
            if (e.key === 'Enter') onNext();
        });
        $('open-folder-btn').addEventListener('click', () => send('openFolder', { dir: (state.result && (state.result.leftover || state.result.dir)) || state.dir }));
        $('open-log-btn').addEventListener('click', () => send('openLog'));
        $('confirm-close-stay').addEventListener('click', hideCloseConfirm);
        $('confirm-close-quit').addEventListener('click', () => {
            hideCloseConfirm();
            send('close');
        });
        document.querySelectorAll('.setup-win-btn').forEach((el) => {
            el.addEventListener('click', () => {
                if (el.dataset.action === 'minimize') send('minimize');
                else requestClose();
            });
        });
        document.addEventListener('keydown', (e) => {
            if (e.key === 'Escape' && !$('confirm-close').hidden) hideCloseConfirm();
        });
        // links inside text (if a custom string adds one) open in the default browser
        document.addEventListener('click', (e) => {
            const a = e.target.closest && e.target.closest('a[href^="http"]');
            if (!a) return;
            e.preventDefault();
            send('openUrl', { url: a.href });
        });
        // WebView2 runtimes without app-region support: drag the window from the title bar via the stub
        document.querySelector('.setup-titlebar').addEventListener('mousedown', (e) => {
            if (!host || !state.info || state.info.nativeDrag || e.button !== 0) return;
            if (e.target.closest('button')) return;
            send('drag');
        });
        if (host) host.addEventListener('message', (e) => onHostMessage(e.data));
    }

    function init() {
        document.body.classList.toggle('preview', !host);
        document.body.classList.toggle('no-anim', params.has('noanim'));
        bind();
        state.lang = normalizeLang(params.get('lang')) || 'en';
        applyStaticText();
        send('ready');
    }

    if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', init);
    else init();
})();
