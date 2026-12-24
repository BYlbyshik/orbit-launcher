'use strict';

const callLayoutDefaults = {
  toolbarLayout: 'adaptive', pinCamera: true, pinScreen: true,
  pinQuality: false, pinHelp: false, pinOptions: false
};

function readCallLayout(stored) {
  const layout = { ...callLayoutDefaults };
  if (['adaptive', 'compact', 'labels'].includes(stored?.toolbarLayout)) layout.toolbarLayout = stored.toolbarLayout;
  for (const [key, value] of Object.entries(callLayoutDefaults)) {
    if (typeof value === 'boolean' && typeof stored?.[key] === 'boolean') layout[key] = stored[key];
  }
  return layout;
}

class CallActions {
  constructor(element, dialog, settingsChanged) {
    this.element = element;
    this.settingsChanged = settingsChanged;
    this.toggle = element('callMore');
    this.panel = element('callMenu');
    this.tabs = Array.from(element('callSettingsTabs').querySelectorAll('[role=tab]'));
    const anchor = element('callMenuAnchor');

    this.toggle.addEventListener('click', event => {
      if (this.panel.hidden) {
        this.panel.hidden = false;
        this.toggle.setAttribute('aria-expanded', 'true');
        if (event.detail === 0) this.buttons()[0]?.focus();
      } else this.close();
    });
    this.panel.addEventListener('click', event => {
      if (event.target.closest('button')) this.close(true);
    });
    anchor.addEventListener('keydown', event => {
      if (this.panel.hidden) return;
      if (event.key === 'Escape') {
        event.preventDefault();
        event.stopPropagation();
        this.close(true);
      } else {
        const options = this.buttons();
        const next = this.navigate(event.key, options, dialog.activeElement, 'ArrowUp', 'ArrowDown');
        if (next) { event.preventDefault(); next.focus(); }
      }
    });
    const dismissOutside = event => { if (!anchor.contains(event.target)) this.close(); };
    dialog.addEventListener('pointerdown', dismissOutside);
    dialog.addEventListener('focusin', dismissOutside);

    for (const tab of this.tabs) tab.addEventListener('click', () => this.selectSettings(tab.id));
    element('callSettingsTabs').addEventListener('keydown', event => {
      const next = this.navigate(event.key, this.tabs, dialog.activeElement, 'ArrowLeft', 'ArrowRight');
      if (!next) return;
      event.preventDefault();
      this.selectSettings(next.id);
      next.focus();
    });
  }

  navigate(key, options, selected, previous, following) {
    if (!options.length) return null;
    const current = options.indexOf(selected);
    if (key === 'Home') return options[0];
    if (key === 'End') return options.at(-1);
    if (key === following) return options[(current + 1) % options.length];
    if (key === previous) return current <= 0 ? options.at(-1) : options[current - 1];
    return null;
  }

  buttons() {
    return [...this.panel.querySelectorAll('button:not(:disabled):not([hidden])')];
  }

  close(restoreFocus = false) {
    if (this.panel.hidden) return;
    this.panel.hidden = true;
    this.toggle.setAttribute('aria-expanded', 'false');
    if (restoreFocus && !this.toggle.hidden) this.toggle.focus();
  }

  selectSettings(id) {
    if (!this.tabs.some(tab => tab.id === id)) return;
    for (const tab of this.tabs) {
      const active = tab.id === id;
      tab.tabIndex = active ? 0 : -1;
      tab.setAttribute('aria-selected', String(active));
      this.element(tab.getAttribute('aria-controls')).hidden = !active;
    }
    this.settingsChanged(id);
  }

  apply(layout, settingsOnly) {
    const element = this.element;
    if (settingsOnly) this.close();
    element('callHeaderActions').hidden = settingsOnly;
    element('callControls').dataset.layout = layout.toolbarLayout;

    const media = [['pinCamera', element('camera')], ['pinScreen', element('screen')]];
    const extras = [['pinOptions', element('options')], ['pinQuality', element('qualityToggle')], ['pinHelp', element('askHelp')]];
    const actions = (entries, pinned) => entries.filter(([key]) => layout[key] === pinned).map(([, button]) => button);
    element('callMediaActions').replaceChildren(...actions(media, true));
    element('callMenuMedia').replaceChildren(...actions(media, false));
    element('callPinnedActions').replaceChildren(...actions(extras, true));
    element('callMenuExtras').replaceChildren(...actions(extras, false));
    this.updateDeviceNotice();
  }

  updateDeviceNotice() {
    const attention = ['enableAudio', 'retryMic'].some(id => !this.element(id).hidden);
    this.toggle.hidden = !this.panel.querySelector('button:not([hidden])');
    if (this.toggle.hidden) this.close();
    this.toggle.toggleAttribute('data-notice', attention);
    const text = this.element('callMoreLabel');
    const caption = attention ? 'Звук' : 'Ещё';
    if (text.textContent !== caption) text.textContent = caption;
    const label = attention ? 'Ещё в звонке. Есть действия со звуком' : 'Ещё в звонке';
    if (this.toggle.title !== label) {
      this.toggle.setAttribute('aria-label', label);
      this.toggle.title = label;
    }
  }
}
