const assert = require('node:assert/strict');
const { readFileSync } = require('node:fs');
const path = require('node:path');
const test = require('node:test');
const vm = require('node:vm');

const source = readFileSync(path.join(__dirname, '../Assets/LocalCall/call-actions.js'), 'utf8');
const { CallActions, readCallLayout } = vm.runInNewContext(source + '\n({ CallActions, readCallLayout })');

test('older preferences keep common controls and invalid layout names fall back to adaptive', () => {
  const defaults = readCallLayout();
  assert.equal(defaults.toolbarLayout, 'adaptive');
  assert.equal(defaults.pinCamera, true);
  assert.equal(defaults.pinScreen, true);
  assert.equal(defaults.pinQuality, false);
  const compact = readCallLayout({ toolbarLayout: 'compact', pinCamera: false, pinOptions: true, pinScreen: 'no' });
  assert.equal(compact.toolbarLayout, 'compact');
  assert.equal(compact.pinCamera, false);
  assert.equal(compact.pinOptions, true);
  assert.equal(compact.pinScreen, true);
  assert.equal(readCallLayout({ toolbarLayout: 'unknown' }).toolbarLayout, 'adaptive');
});

test('pinning moves existing buttons between live containers without losing their state', () => {
  const makeSlot = () => ({
    children: [],
    replaceChildren(...buttons) {
      for (const previous of this.children) previous.parent = null;
      this.children = [];
      for (const button of buttons) {
        assert(button, 'the button must still be found during the move');
        if (button.parent) button.parent.children = button.parent.children.filter(item => item !== button);
        button.parent = this;
        this.children.push(button);
      }
    }
  });
  const parts = {
    callHeaderActions: {}, callControls: { dataset: {} }, callMediaActions: makeSlot(), callMenuMedia: makeSlot(),
    callPinnedActions: makeSlot(), callMenuExtras: makeSlot()
  };
  const buttons = { camera: { pressed: true }, screen: {}, options: {}, qualityToggle: {}, askHelp: {} };
  parts.callMediaActions.replaceChildren(buttons.camera, buttons.screen);
  parts.callMenuExtras.replaceChildren(buttons.options, buttons.qualityToggle, buttons.askHelp);
  const controller = Object.assign(Object.create(CallActions.prototype), {
    element(name) { return parts[name] ?? (buttons[name]?.parent ? buttons[name] : null); },
    updateDeviceNotice() {}
  });

  controller.apply(readCallLayout({ toolbarLayout: 'compact', pinCamera: false, pinQuality: true }), false);
  assert.equal(buttons.camera.parent, parts.callMenuMedia);
  assert.equal(buttons.camera.pressed, true);
  assert.equal(buttons.qualityToggle.parent, parts.callPinnedActions);
  assert.equal(parts.callControls.dataset.layout, 'compact');
  controller.apply(readCallLayout(), false);
  assert.equal(buttons.camera.parent, parts.callMediaActions);
  assert.equal(buttons.qualityToggle.parent, parts.callMenuExtras);
});
