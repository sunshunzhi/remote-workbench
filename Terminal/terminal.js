'use strict';

const bridge = window.chrome.webview;
const workspace = document.getElementById('workspace');
const clipboardMenu = document.getElementById('clipboard-menu');
const clipboardCopy = document.getElementById('clipboard-copy');
const clipboardPaste = document.getElementById('clipboard-paste');
const sessions = new Map();
let active = null;
let appLight = false;
let workspaceVisible = false;
let fitTimer;

window.remoteWorkbenchClipboard = Object.freeze({
  selection(id) {
    return id === active ? sessions.get(id)?.terminal.getSelection() ?? null : null;
  },
  bracketedPaste(id) {
    return id === active && sessions.get(id)?.terminal.modes.bracketedPasteMode === true;
  },
});

const terminalThemes = {
  light: { background: '#FFFFFF', foreground: '#20232E', cursor: '#525DC6',
    selectionBackground: '#DDE1FF', green: '#16694c', cyan: '#056572',
    yellow: '#855013', blue: '#225c9a', brightGreen: '#16694c', brightCyan: '#056572' },
  dark: { background: '#111319', foreground: '#F1F2F6', cursor: '#A3AFFF',
    selectionBackground: '#353C60', green: '#75C6A2', cyan: '#72d9ef' },
};

function applyTheme(view) {
  view.terminal.options.theme = terminalThemes[(view.lightOverride ?? appLight) ? 'light' : 'dark'];
}

function updateBackground() {
  const light = sessions.get(active)?.lightOverride ?? appLight;
  document.documentElement.dataset.theme = light ? 'light' : 'dark';
}

function send(type, id, fields = {}) {
  bridge.postMessage({ type, id, ...fields });
}

function copySelection(id, terminal) {
  send('copy', id, { data: terminal.getSelection() });
}

function consumeShortcut(event, action) {
  event.preventDefault();
  event.stopPropagation();
  if (!event.repeat) action();
  return false;
}

function handleClipboardShortcut(event, id, view) {
  if (event.type !== 'keydown' || event.altKey || event.metaKey || event.isComposing) return true;
  const { terminal } = view;
  if (event.ctrlKey && event.shiftKey && event.code === 'KeyP')
    return consumeShortcut(event, () => send('commands', id));
  const copy = event.ctrlKey && ((event.code === 'KeyC' && (event.shiftKey || terminal.hasSelection())) ||
    (event.code === 'Insert' && !event.shiftKey));
  if (copy) return consumeShortcut(event, () => copySelection(id, terminal));

  const paste = (event.ctrlKey && event.code === 'KeyV' && (event.shiftKey || view.plainPaste)) ||
    (!event.ctrlKey && event.shiftKey && event.code === 'Insert');
  if (paste) return consumeShortcut(event, () => send('paste', id));
  return true;
}

function closeClipboardMenu(refocus = false) {
  if (clipboardMenu.hidden) return;
  clipboardMenu.hidden = true;
  if (refocus) sessions.get(active)?.terminal.focus();
}

workspace.addEventListener('contextmenu', event => {
  const view = sessions.get(active);
  if (!view) return;
  event.preventDefault();
  clipboardCopy.disabled = !view.terminal.hasSelection();
  clipboardPaste.querySelector('kbd').textContent = view.plainPaste ? 'Ctrl+V' : 'Ctrl+Shift+V';
  clipboardMenu.hidden = false;
  const margin = 5;
  clipboardMenu.style.left = Math.max(margin, Math.min(event.clientX, innerWidth - clipboardMenu.offsetWidth - margin)) + 'px';
  clipboardMenu.style.top = Math.max(margin, Math.min(event.clientY, innerHeight - clipboardMenu.offsetHeight - margin)) + 'px';
  (clipboardCopy.disabled ? clipboardPaste : clipboardCopy).focus();
});

clipboardCopy.addEventListener('click', () => {
  const view = sessions.get(active);
  if (view) copySelection(active, view.terminal);
  closeClipboardMenu(true);
});
clipboardPaste.addEventListener('click', () => {
  if (active) send('paste', active);
  closeClipboardMenu(true);
});
clipboardMenu.addEventListener('keydown', event => {
  if (event.key === 'Escape' || event.key === 'Tab') {
    event.preventDefault();
    closeClipboardMenu(true);
  } else if (event.key === 'ArrowDown' || event.key === 'ArrowUp' || event.key === 'Home' || event.key === 'End') {
    event.preventDefault();
    const focusCopy = event.key === 'Home' || (event.key !== 'End' && document.activeElement === clipboardPaste);
    (focusCopy && !clipboardCopy.disabled ? clipboardCopy : clipboardPaste).focus();
  }
});
document.addEventListener('pointerdown', event => {
  if (!clipboardMenu.contains(event.target)) closeClipboardMenu();
}, true);
window.addEventListener('blur', () => closeClipboardMenu());
window.addEventListener('resize', () => closeClipboardMenu());

function create(id) {
  if (sessions.has(id)) return sessions.get(id);
  const pane = document.createElement('div');
  pane.className = 'pane';
  workspace.append(pane);
  const terminal = new Terminal({
    fontFamily: 'Cascadia Mono, Consolas, Microsoft YaHei UI, monospace',
    fontSize: 14, lineHeight: 1.18, cursorBlink: true, scrollback: 5000, rightClickSelectsWord: false,
    theme: terminalThemes[appLight ? 'light' : 'dark'],
  });
  const fit = new FitAddon.FitAddon();
  const search = new SearchAddon.SearchAddon();
  terminal.loadAddon(fit);
  terminal.loadAddon(search);
  terminal.open(pane);
  terminal.onData(data => send('data', id, { data }));
  terminal.onResize(({ cols, rows }) => send('resize', id, { cols, rows }));
  terminal.parser.registerOscHandler(52, () => true);
  const view = { pane, terminal, fit, search, lightOverride: null, plainPaste: true };
  terminal.attachCustomKeyEventHandler(event => handleClipboardShortcut(event, id, view));
  pane.addEventListener('copy', event => {
    if (!terminal.hasSelection()) return;
    event.preventDefault();
    event.stopImmediatePropagation();
    copySelection(id, terminal);
  }, true);
  pane.addEventListener('paste', event => {
    event.preventDefault();
    event.stopImmediatePropagation();
    send('paste', id);
  }, true);
  sessions.set(id, view);
  return view;
}

function fitActive() {
  const view = sessions.get(active);
  if (workspaceVisible && view && view.pane.clientWidth > 0 && view.pane.clientHeight > 0) view.fit.fit();
}

function scheduleFit() {
  clearTimeout(fitTimer);
  // WPF can report a transient size while it switches workspaces.
  if (workspaceVisible) fitTimer = setTimeout(fitActive, 100);
}

bridge.addEventListener('message', ({ data: message }) => {
  const { type, id, data } = message;
  if (type === 'appTheme') {
    appLight = data === true;
    for (const view of sessions.values()) applyTheme(view);
    updateBackground();
    return;
  }
  if (type === 'workspace') {
    workspaceVisible = data === true;
    if (!workspaceVisible) closeClipboardMenu();
    scheduleFit();
    return;
  }
  if (type === 'select') {
    if (id !== active) {
      closeClipboardMenu();
      if (active) sessions.get(active)?.pane.classList.remove('active');
      active = id;
      if (active) {
        const view = create(active);
        if (data) {
          view.terminal.options.fontSize = data.fontSize;
          view.lightOverride = data.lightTheme;
          view.plainPaste = data.plainPaste;
          applyTheme(view);
        }
        view.pane.classList.add('active');
      }
      updateBackground();
    }
    scheduleFit();
    return;
  }
  if (type === 'close') {
    const view = sessions.get(id);
    if (view) {
      view.terminal.dispose();
      view.pane.remove();
      sessions.delete(id);
    }
    if (active === id) {
      closeClipboardMenu();
      active = null;
    }
    updateBackground();
    return;
  }
  if (!id) return;
  const view = create(id);
  if (type === 'write') view.terminal.write(Uint8Array.from(atob(data), byte => byte.charCodeAt(0)));
  else if (type === 'text') view.terminal.write(data);
  else if (type === 'pasteShortcut') view.plainPaste = data === true;
  else if (type === 'search') {
    const found = view.search.findNext(data);
    send('searchResult', id, { found });
  } else if (type === 'font') {
    view.terminal.options.fontSize = data;
    scheduleFit();
  } else if (type === 'theme') {
    view.lightOverride = typeof data === 'boolean' ? data : null;
    applyTheme(view);
    if (active === id) updateBackground();
  } else if (type === 'snapshot') {
    const buffer = view.terminal.buffer.active;
    const lines = [];
    for (let i = Math.max(0, buffer.length - 4000); i < buffer.length; i++) {
      lines.push(buffer.getLine(i)?.translateToString(true) ?? '');
    }
    send('snapshot', id, { data: lines.join('\r\n').slice(-160000) });
  } else if (type === 'focus') view.terminal.focus();
});
new ResizeObserver(scheduleFit).observe(workspace);
send('ready', null);

