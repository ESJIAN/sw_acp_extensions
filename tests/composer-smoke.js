// From repo root after build: npm install --prefix ./obj/composer-tests --no-save jsdom@26
// node tests/composer-smoke.js
const { JSDOM } = require('../obj/composer-tests/node_modules/jsdom');
const assert = require('node:assert/strict');
const html = require('node:fs').readFileSync('src/SolidWorksAcpAddin/obj/sidebar.html', 'utf8');
assert.doesNotMatch(html, /__ACP_[A-Z_]+__/);
const sent = [];
let receive;
const { window } = new JSDOM(html, {
  runScripts: 'dangerously', pretendToBeVisual: true, url: 'https://localhost/',
  beforeParse(w) {
    w.chrome = { webview: { postMessage: m => sent.push(m), addEventListener: (_, fn) => { receive = fn; } } };
    w.matchMedia = () => ({ matches: false, addEventListener() {} });
    w.HTMLElement.prototype.scrollIntoView = () => {};
  }
});
const msg = (type, fields = {}) => receive({ data: { type, ...fields } });
const find = css => window.document.querySelector(css);
const input = find('#promptInput');
function type(text) {
  input.focus();
  input.value = text;
  input.dispatchEvent(new window.Event('input', { bubbles: true }));
}
function key(key) {
  input.dispatchEvent(new window.KeyboardEvent('keydown', { key, bubbles: true, cancelable: true }));
}
const selection = { documentTitle: '测试件', measurement: { gap: 5 }, selections: [
  { kind: 'Face', name: '面1', persistRef: 'p1', geometry: { diameterMm: 10 } },
  { kind: 'Feature', name: '凸台-拉伸1', persistRef: 'p2', referencedPath: 'part.sldprt' }
] };
const skill = { name: 'solidworks-acp-ops', description: '三维建模', path: 'test/SKILL.md', source: '共享' };
msg('init_state', { settings: { activeProfileId: 'a', profiles: [{ id: 'a', name: 'Codex' }] }, selection });
msg('agent_connected', { info: { sessionId: 's', agentName: 'Codex' } });
msg('agent_skills_updated', { skills: [skill] });
msg('session_update', { params: { sessionId: 's', update: { sessionUpdate: 'available_commands_update',
  availableCommands: [{ name: 'compact', description: '压缩' }] } } });
type('mail@abc');
assert(find('#mentionPopover').hidden);
type('@');
key('ArrowDown');
msg('selection_snapshot', { selection });
key('Enter');
assert.equal(input.value, '@面1 ');
assert(find('.context-pill').title.includes('Ø10mm'));
find('.context-pill').click();
assert.equal(input.value, '');
type('检查，@拉伸');
key('Tab');
assert.equal(input.value, '检查，@凸台-拉伸1 ');
type(input.value + '/solid');
assert(find('#slashPopover').textContent.includes(skill.name));
key('Escape');
type('检查，@凸台-拉伸1 /建模');
key('Enter');
assert.equal(input.value, '检查，@凸台-拉伸1 /solidworks-acp-ops ');
assert(!sent.some(m => m.type === 'send_prompt'));
find('#chkAttachSelection').checked = false;
key('Enter');
const payload = sent.at(-1);
assert.equal(payload.type, 'send_prompt');
assert.equal(payload.selection, null);
assert.equal(payload.mentionedItems[0].persistRef, 'p2');
assert.equal(payload.mentionedItems[0].nativeMeasure.gap, 5);
assert.equal(payload.skillReferences[0].path, skill.path);
assert(find('.msg.user').textContent.includes('/solidworks-acp-ops'));
assert(!find('.context-pill'));
msg('prompt_completed');
find('#chkAttachSelection').checked = true;
find('.chip-mention').click();
key('Enter');
assert.equal(sent.at(-1).selection.selections.length, 1);
assert.equal(sent.at(-1).mentionedItems[0].geometry.diameterMm, 10);
msg('prompt_completed');
type('/压缩');
key('Enter');
assert.equal(input.value, '/compact ');
for (const [name, action] of [['capture', 'capture_selection'], ['refresh-skills', 'request_agent_skills'], ['new', 'new_conversation']]) {
  type('/' + name);
  key('Enter');
  assert.equal(sent.at(-1).type, action);
}
type('@全部');
key('Enter');
assert.equal(window.document.querySelectorAll('.context-pill').length, 2);
type('@文档');
key('Enter');
assert.equal(input.value, '@测试件 ');
type('@Face');
key('Escape');
assert(find('#mentionPopover').hidden);
type('@无匹配项');
key('Enter');
assert.equal(input.value, '@无匹配项');
msg('selection_snapshot', { selection: { selections: [
  { name: 'Face', kind: 'Face', persistRef: '1' }, { name: 'Face', kind: 'Face', persistRef: '2' }
] } });
type('@全部');
key('Enter');
assert.equal(input.value, '@Face @Face#2 ');
find('.context-pill').click();
assert.equal(input.value, '@Face#2 ');
assert.equal(window.document.querySelectorAll('.context-pill').length, 1);
msg('selection_snapshot', { selection: { selections: [] } });
type('@');
find('#mentionPopover .completion-row').click();
assert.equal(sent.at(-1).type, 'capture_selection');

// Web URL paste interception, smart abbreviation, expand/remove, and lossless send_prompt
function paste(text) {
  input.focus();
  const ev = new window.Event('paste', { bubbles: true, cancelable: true });
  Object.defineProperty(ev, 'clipboardData', { value: { getData: t => (t === 'text/plain' ? text : '') } });
  input.dispatchEvent(ev);
  return ev;
}
type('');
const ghUrl = 'https://github.com/example-org/sw_acp_extensions/blob/main/docs/getting-started.md';
const ev1 = paste(ghUrl);
assert.equal(ev1.defaultPrevented, true);
assert.equal(input.value, '');
let webPills = window.document.querySelectorAll('.web-link-pill');
assert.equal(webPills.length, 1);
assert.equal(webPills[0].title, ghUrl);
assert(webPills[0].textContent.includes('GitHub'));
assert(sent.some(m => m.type === 'resolve_web_title' && m.url === ghUrl));
// Deduplication on pasting same URL again
paste(ghUrl);
assert.equal(window.document.querySelectorAll('.web-link-pill').length, 1);
// Async C# title upgrade
msg('web_title_resolved', { url: ghUrl, title: 'Getting Started Guide - SW ACP' });
assert(find('.web-link-pill').textContent.includes('Getting Started Guide'));
// Expand raw URL back into input
find('.web-link-expand').click();
assert.equal(input.value, ghUrl);
assert.equal(window.document.querySelectorAll('.web-link-pill').length, 0);
// Standalone multiple URLs
type('');
const feishuUrl = 'https://myteam.feishu.cn/wiki/CG3vwAbCdEfGhIjKlMnOpQrStUvWxYz';
paste(ghUrl + '\n' + feishuUrl);
webPills = window.document.querySelectorAll('.web-link-pill');
assert.equal(webPills.length, 2);
assert(webPills[1].textContent.includes('飞书'));
// Remove one pill via ×
webPills[0].querySelector('.web-link-remove').click();
assert.equal(window.document.querySelectorAll('.web-link-pill').length, 1);
// Mixed prose + long URL
type('请参考 ');
input.setSelectionRange(input.value.length, input.value.length);
const mixedEv = paste('文档 ' + ghUrl + ' 和短链 https://a.co/1');
assert.equal(mixedEv.defaultPrevented, true);
assert(input.value.includes('[GitHub ·'));
assert(input.value.includes('https://a.co/1'));
assert(!input.value.includes(ghUrl));
assert.equal(window.document.querySelectorAll('.web-link-pill').length, 2);
// Lossless outgoing send_prompt payload + clickable msg pill
key('Enter');
const webPayload = sent.at(-1);
assert.equal(webPayload.type, 'send_prompt');
assert.equal(webPayload.webLinks.length, 2);
assert(webPayload.webLinks.some(w => w.url === feishuUrl));
assert(webPayload.webLinks.some(w => w.url === ghUrl));
assert.equal(window.document.querySelectorAll('.web-link-pill').length, 0);
const msgWebPills = window.document.querySelectorAll('.msg.user .msg-web-pill');
assert(msgWebPills.length >= 2);
msgWebPills[0].click();
assert.equal(sent.at(-1).type, 'open_url');
assert.equal(sent.at(-1).url, feishuUrl);

async function testChoices() {
  msg('prompt_completed');
  const reset = () => msg('conversation_loaded', { conversation: { id: 'choice', entries: [] } });
  const update = update => msg('session_update', { params: { sessionId: 's', update } });
  const chunk = text => update({ sessionUpdate: 'agent_message_chunk', content: { type: 'text', text } });
  const all = selector => Array.from(window.document.querySelectorAll(selector));
  const frame = () => new Promise(resolve => window.requestAnimationFrame(resolve));
  const question = { question: '选哪种？', recommended: 1, options: [
    { label: '铜柱', description: '易维护' }, { label: '卡扣' }
  ] };
  const hostile = '<img src=x onerror=alert(1)>';
  const fence = '\x60\x60\x60';
  reset();
  const saveCount = () => sent.filter(m => m.type === 'save_conversation_snapshot').length;
  const beforeStreaming = saveCount();
  chunk(fence + 'acp-choices');
  await frame();
  assert.match(find('.assistant').textContent, /正在接收方案/);
  chunk('\n' + JSON.stringify({ title: hostile, questions: [question] }));
  await frame();
  assert.match(find('.assistant').textContent, /正在接收方案/);
  assert(!find('.assistant pre'));
  chunk('\n' + fence);
  await frame();
  assert(!find('.choice-card img'));
  assert(find('.choice-card').textContent.includes(hostile));
  assert(find('.choice-opt input[type=radio]').checked);
  assert.match(find('.choice-opt').textContent, /推荐.*易维护/s);
  all('.choice-opt')[1].click();
  const note = find('.choice-custom-wrap input');
  note.value = '厚度 2mm';
  note.dispatchEvent(new window.Event('input', { bubbles: true }));
  chunk('\n请选择方案？\n1. A\n2. B');
  assert.equal(saveCount(), beforeStreaming);
  msg('prompt_completed');
  assert.equal(saveCount(), beforeStreaming + 1);
  assert.equal(all('.choice-card').length, 1);
  const expected = '我选择：卡扣\n补充说明：厚度 2mm';
  const count = sent.filter(m => m.type === 'send_prompt').length;
  find('.choice-card footer button:last-child').click();
  assert.equal(input.value, expected);
  assert.equal(window.document.activeElement, input);
  assert.equal(sent.filter(m => m.type === 'send_prompt').length, count);
  type('保留草稿');
  find('.choice-card .primary').click();
  assert.deepEqual(JSON.parse(JSON.stringify(sent.at(-1))), {
    type: 'send_prompt', conversationId: 'choice', text: expected,
    selection: null, mentionedItems: [], skillReferences: [], webLinks: []
  });
  assert.equal(input.value, '保留草稿');
  const saved = JSON.parse(JSON.stringify(sent.at(-2).conversation));
  msg('prompt_completed');
  reset();
  msg('conversation_loaded', { conversation: saved });
  assert.equal(find('.choice-status').textContent, '已提交');
  assert(find('.choice-card fieldset').disabled);
  assert(all('.choice-opt input')[1].checked);
  assert.equal(find('.choice-custom-wrap input').value, '厚度 2mm');

  reset();
  chunk(fence + 'acp-choices\n{' + hostile + '\n' + fence);
  msg('prompt_completed');
  assert.match(find('.assistant').textContent, /无法解析/);
  assert(!find('.assistant img, .assistant pre, .choice-card'));
  reset();
  chunk(fence + 'acp-choices\n' + JSON.stringify({ questions: [{ ...question, multi: true }] }) + '\n' + fence);
  msg('prompt_completed');
  assert(find('.choice-opt input[type=checkbox]').checked);
  find('.choice-custom-wrap button').click();
  assert(find('.choice-card .primary').disabled);
  const custom = find('.choice-custom-wrap input');
  custom.value = '焊接';
  custom.dispatchEvent(new window.Event('input', { bubbles: true }));
  find('.choice-card .primary').click();
  assert.equal(sent.at(-1).text, '我选择：焊接');
  msg('prompt_completed');
  reset();
  chunk('1. **方案一：铜柱** 易维护\n2. **方案二：卡扣**\n请选择方案？');
  msg('prompt_completed');
  assert.equal(all('.choice-opt').length, 2);
  assert.match(find('.choice-opt').textContent, /方案一：铜柱/);
  assert(!window.AcpChoices.proposal('操作步骤\n1. 新建\n2. 保存'));
  assert(window.AcpChoices.proposal('请选择\nA. A\nB. B'));
  assert(window.AcpChoices.proposal('- **方案 A**\n- **方案 B**'));

  reset();
  const tool = { title: 'AskUserQuestion', toolCallId: 'ask', rawInput: { questions: [
    question, { question: '材料？', is_multi_select: true, options: ['铜', '铝'] }
  ] } };
  update({ ...tool, sessionUpdate: 'tool_call' });
  update({ ...tool, sessionUpdate: 'tool_call_update' });
  chunk('请选择？\n1. A\n2. B');
  msg('prompt_completed');
  assert.equal(all('.choice-card').length, 1);
  assert.equal(all('.choice-opt input[type=checkbox]').length, 2);
  all('.choice-opt input[type=checkbox]').forEach(box => box.click());
  find('.choice-card .primary').click();
  assert.equal(sent.at(-1).text, '我的方案选择：\n1. 选哪种？ → 铜柱\n2. 材料？ → 铜、铝');
  msg('prompt_completed');
  reset();
  update({ sessionUpdate: 'tool_call', title: 'request_user_input', toolCallId: 'late' });
  update({ sessionUpdate: 'tool_call_update', toolCallId: 'late',
    rawInput: JSON.stringify({ questions: [{ ...question, multiSelect: true }] }) });
  msg('prompt_completed');
  assert(find('.choice-opt input[type=checkbox]').checked);
}

function testBusySendModesAndQueue() {
  msg('prompt_completed');
  msg('conversation_loaded', { conversation: { id: 'qconv', entries: [] } });
  const all = selector => Array.from(window.document.querySelectorAll(selector));

  // 1. Toggle busySendMode queue <-> interrupt and verify persistence messages
  assert.equal(find('#busySendModeLabel').textContent, '队列');
  find('#btnBusySendMode').click();
  assert.equal(find('#busySendModeLabel').textContent, '打断');
  assert.deepEqual(JSON.parse(JSON.stringify(sent.at(-1))), { type: 'set_busy_send_mode', mode: 'interrupt' });
  find('#btnBusySendMode').click();
  assert.equal(find('#busySendModeLabel').textContent, '队列');
  assert.deepEqual(JSON.parse(JSON.stringify(sent.at(-1))), { type: 'set_busy_send_mode', mode: 'queue' });

  // Verify settings drawer sync
  find('#btnSettings').click();
  assert.equal(find('#cfgBusySendMode').value, 'queue');
  find('#cfgBusySendMode').value = 'interrupt';
  find('#btnSaveSettings').click();
  assert.equal(find('#busySendModeLabel').textContent, '打断');
  assert.equal(window.localStorage.getItem('swAcp.busySendMode'), 'interrupt');
  find('#btnBusySendMode').click();
  assert.equal(find('#busySendModeLabel').textContent, '队列');

  // 2. Start an active turn (isBusy = true) and verify composer stays enabled
  type('第一轮主任务');
  key('Enter');
  assert.equal(input.disabled, false);
  assert.equal(find('#btnCancel').style.display, 'inline-flex');
  assert.equal(find('#btnSend').disabled, true);

  // Enqueue #1 with @ mention + web link pill
  msg('selection_snapshot', { selection });
  type('@面1 ');
  const qUrl = 'https://github.com/solidworks-acp/sw_acp_extensions/blob/main/README.md';
  const pev = new window.Event('paste', { bubbles: true, cancelable: true });
  Object.defineProperty(pev, 'clipboardData', { value: { getData: t => (t === 'text/plain' ? qUrl : '') } });
  input.dispatchEvent(pev);
  assert.equal(find('#btnSend').disabled, false);
  const sendCountBeforeQueue = sent.filter(m => m.type === 'send_prompt').length;
  key('Enter');
  assert.equal(sent.filter(m => m.type === 'send_prompt').length, sendCountBeforeQueue);
  assert.equal(find('#promptQueueBar').hidden, false);
  assert.equal(all('.prompt-queue-item').length, 1);
  assert.equal(find('#promptQueueTitle').textContent, '待发队列 (1)');

  // Enqueue #2 and #3
  type('队列第二条');
  key('Enter');
  type('队列第三条');
  key('Enter');
  assert.equal(all('.prompt-queue-item').length, 3);
  assert.equal(find('#btnClearQueue').hidden, false);

  // Edit #1 restores text + @ mention + web link pill back into composer
  all('.prompt-queue-item [data-pq-act="edit"]')[0].click();
  assert.equal(all('.prompt-queue-item').length, 2);
  assert(input.value.includes('@面1'));
  assert.equal(all('.web-link-pill').length, 1);
  // Re-enqueue it back
  key('Enter');
  assert.equal(all('.prompt-queue-item').length, 3);

  // Remove middle item (#2)
  all('.prompt-queue-item [data-pq-act="remove"]')[1].click();
  assert.equal(all('.prompt-queue-item').length, 2);

  // 3. Normal turn completion auto-drains FIFO (#1)
  const sentPrompts = () => sent.filter(m => m.type === 'send_prompt');
  msg('prompt_completed', { stopReason: 'end_turn', cancelled: false });
  assert.equal(sentPrompts().length, sendCountBeforeQueue + 1);
  assert.equal(sentPrompts().at(-1).text, '队列第二条');
  assert.equal(all('.prompt-queue-item').length, 1);

  // 4. Manual Stop while queue is non-empty -> cancels turn and pauses auto-drain
  find('#btnCancel').click();
  assert.equal(sent.at(-1).type, 'cancel_turn');
  assert.equal(find('#promptQueuePausedBadge').hidden, false);
  const sendsBeforeManualCancel = sentPrompts().length;
  msg('prompt_cancelled', { stopReason: 'cancelled', cancelled: true });
  assert.equal(sentPrompts().length, sendsBeforeManualCancel);
  assert.equal(all('.prompt-queue-item').length, 1);

  // 5. Start a new turn and test one-shot Alt+Enter Interrupt-Send while queue still has items
  type('新回合主任务');
  key('Enter');
  type('紧急插队指令');
  input.dispatchEvent(new window.KeyboardEvent('keydown', { key: 'Enter', altKey: true, bubbles: true, cancelable: true }));
  assert.equal(sent.at(-1).type, 'cancel_turn');
  msg('prompt_cancelled', { stopReason: 'cancelled', cancelled: true });
  assert.equal(sentPrompts().at(-1).text, '紧急插队指令');
  // Remaining queued item is preserved
  assert.equal(all('.prompt-queue-item').length, 1);

  // 6. Queue item quick action "立即打断发送"
  all('.prompt-queue-item [data-pq-act="interrupt"]')[0].click();
  assert.equal(sent.at(-1).type, 'cancel_turn');
  msg('prompt_cancelled', { stopReason: 'cancelled', cancelled: true });
  assert(sentPrompts().at(-1).text.includes('@面1'));
  assert.equal(sentPrompts().at(-1).webLinks.length, 1);
  assert.equal(find('#promptQueueBar').hidden, true);
  msg('prompt_completed', { stopReason: 'end_turn', cancelled: false });

  // 7. Session-tab isolation
  type('A会话运行中');
  key('Enter');
  type('A会话排队消息');
  key('Enter');
  assert.equal(all('.prompt-queue-item').length, 1);
  msg('conversation_loaded', { conversation: { id: 'qconv_b', entries: [] } });
  assert.equal(find('#promptQueueBar').hidden, true);
  msg('conversation_loaded', { conversation: { id: 'qconv', entries: [] } });
  assert.equal(all('.prompt-queue-item').length, 1);
  msg('prompt_completed', { stopReason: 'end_turn', cancelled: false });
}

async function testImages() {
  msg('prompt_completed');
  msg('conversation_loaded', { conversation: { id: 'images', entries: [] } });
  type('');
  assert.equal(find('#addinVersion').textContent, 'v1.0.7.0');
  // jsdom provides FileReader, but no raster decoder.
  window.Image = class { naturalWidth = 1; naturalHeight = 1; async decode() {} };
  const data = 'iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=';
  const file = new window.File([Buffer.from(data, 'base64')], 'capture.png', { type: 'image/png' });
  function transfer(text, drop = false) {
    const event = new window.Event(drop ? 'drop' : 'paste', { bubbles: true, cancelable: true });
    Object.defineProperty(event, drop ? 'dataTransfer' : 'clipboardData', { value: {
      getData: () => text, files: drop ? [file] : [],
      items: drop ? [] : [{ kind: 'file', type: file.type, getAsFile: () => file }]
    } });
    input.dispatchEvent(event);
    return event.defaultPrevented;
  }
  async function ready() {
    for (let n = 0; n < 50 && !find('.composer-img-card'); n++)
      await new Promise(resolve => window.requestAnimationFrame(resolve));
    assert(find('.composer-img-card'));
  }
  function preview(selector) {
    find(selector).click();
    assert(find('#imgLightbox.open'));
    assert.equal(find('#lightboxImg').src, 'data:image/png;base64,' + data);
    find('#btnLightboxClose').click();
  }
  assert(!transfer('Word text with a preview'));
  assert(transfer(''));
  await ready();
  preview('.composer-img-preview');
  find('.composer-img-remove').click();
  assert(!find('.composer-img-card'));
  assert(transfer('D:\\capture.png'));
  await ready();
  key('Enter');
  const prompt = sent.at(-1);
  assert.equal(prompt.type, 'send_prompt');
  assert.equal(prompt.images.length, 1);
  assert.equal(prompt.images[0].mimeType, 'image/png');
  assert.equal(prompt.images[0].data, data);
  assert(!find('.composer-img-card'));
  preview('.msg.user .chat-img-card');
  const saved = JSON.parse(JSON.stringify(sent.filter(m => m.type === 'save_conversation_snapshot').at(-1).conversation));
  assert(!JSON.stringify(saved).includes(data));
  assert.match(saved.entries[0].images[0].src, /^attachments\/[a-f0-9]{32}\.png$/);
  assert(transfer('', true));
  await ready();
  key('Enter');
  assert.equal(find('.pq-images').textContent.trim(), '1');
  find('[data-pq-act="edit"]').click();
  preview('.composer-img-preview');
  key('Enter');
  find('[data-pq-act="interrupt"]').click();
  assert.equal(sent.at(-1).type, 'cancel_turn');
  msg('prompt_cancelled', { cancelled: true });
  const interrupted = sent.filter(m => m.type === 'send_prompt').at(-1);
  assert.notEqual(interrupted.images[0].id, prompt.images[0].id);
  assert.equal(interrupted.images[0].data, data);
  msg('prompt_completed');
  msg('conversation_loaded', { conversation: saved });
  preview('.msg.user .chat-img-card');
  // A fresh attachment key forces a cache miss, like restarting the host.
  const coldPath = 'attachments/00000000000000000000000000000001.png';
  saved.entries[0].images[0].src = coldPath;
  msg('conversation_loaded', { conversation: saved });
  const request = sent.find(m => m.type === 'load_local_image' && m.path === coldPath);
  assert(request);
  msg('local_image_loaded', { requestId: request.requestId, ok: true, path: coldPath, dataUrl: 'data:image/png;base64,' + data });
  preview('.msg.user .chat-img-card');
  const count = () => sent.filter(m => m.type === 'send_prompt').length;
  const before = count();
  assert(transfer(''));
  key('Enter');
  for (let n = 0; n < 50 && before === count(); n++)
    await new Promise(resolve => window.requestAnimationFrame(resolve));
  assert.equal(count(), before + 1);
  assert.equal(sent.filter(m => m.type === 'send_prompt').at(-1).images[0].data, data);
}

testChoices().then(async () => {
  testBusySendModesAndQueue();
  await testImages();
  console.log('Composer, choices, busy-send mode, queue and image smoke passed');
})
  .catch(error => { console.error(error); process.exitCode = 1; })
  .finally(() => window.close());
