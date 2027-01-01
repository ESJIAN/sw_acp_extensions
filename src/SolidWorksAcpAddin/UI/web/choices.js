(function () {
  'use strict';
  const { escapeHtml: esc } = window.AcpMarkdown;
  const { icon } = window.AcpIcons;
  const clean = value => typeof value === 'string' ? value.trim() : '';
  let serial = 0;

  function parse(raw) {
    if (typeof raw === 'string') {
      try { raw = JSON.parse(raw); } catch { return null; }
    }
    if (!Array.isArray(raw?.questions) || !raw.questions.length) return null;
    const questions = [];
    for (const q of raw.questions) {
      if (!clean(q?.question) || !Array.isArray(q.options) || !q.options.length) return null;
      const options = q.options.map(o => ({
        label: clean(typeof o === 'string' ? o : o?.label),
        description: clean(o?.description)
      }));
      if (options.some(o => !o.label)) return null;
      questions.push({
        question: clean(q.question), options,
        multi: q.multi === true || q.multiSelect === true || q.is_multi_select === true,
        recommended: Number.isInteger(q.recommended) ? q.recommended : 0
      });
    }
    return { title: clean(raw.title) || '方案选择', questions };
  }

  function proposal(text) {
    const lines = text.replace(/```[\s\S]*?(?:```|$)/g, '\n---\n').trim().split(/\r?\n/)
      .map(line => line.trim()).filter(Boolean);
    const item = /^(?:(\d+|[A-F])[.、)）:：]|([-*+]))\s+(.+)$/i;
    const plain = s => s.replace(/^#+\s*|\*\*|__/g, '').trim();
    const after = [];
    while (lines.length && !item.test(lines.at(-1)) && after.length < 2) after.unshift(lines.pop());
    const options = [];
    const markers = [];
    while (lines.length && item.test(lines.at(-1))) {
      const [, index, bullet, body] = lines.pop().match(item);
      if (options.length === 6) return null;
      const bold = body.match(/^\*\*(.+?)\*\*(.*)$/);
      options.unshift({ label: plain(bold ? bold[1] : body), description: bold ? plain(bold[2]).replace(/^[：:—-]\s*/, '') : '' });
      markers.unshift(index ? index.toUpperCase() : bullet);
    }
    if (options.length < 2 || options.some(o => !o.label)) return null;
    const sequence = markers.join('');
    if (!['123456', 'ABCDEF', '------', '******', '++++++'].some(s => s.startsWith(sequence))) return null;
    const ask = /[?？]|请选择|选哪|确认|方案/;
    const question = [...after, lines.at(-1) || ''].find(line => ask.test(line));
    if (!question && !options.every(o => /^方案/.test(o.label))) return null;
    return parse({ questions: [{ question: question ? plain(question) : '请选择方案', options }] });
  }

  function format(questions, answers) {
    const rows = questions.map((q, i) => {
      const { selected, note } = answers[i];
      const labels = selected.map(n => q.options[n].label).join('、');
      return labels && note ? labels + '\n补充说明：' + note : labels || note;
    });
    if (rows.some(row => !row)) return '';
    if (rows.length === 1) return '我选择：' + rows[0];
    return '我的方案选择：\n' + rows.map((row, i) => (i + 1) + '. ' + questions[i].question + ' → ' + row).join('\n');
  }

  function mount(parent, model, act) {
    const card = document.createElement('section');
    card.className = 'choice-card';
    const id = ++serial;
    const { questions, answers } = model;
    card.innerHTML = `<header>${icon('choices', 16)}<strong>${esc(model.title)}</strong><span class="choice-status"></span></header>` +
      questions.map((q, i) => `<fieldset><legend>${esc(q.question)} ${q.multi ? '<span class="choice-tag">可多选</span>' : ''}</legend>
        ${q.options.map((o, n) => {
          const recommended = n + 1 === q.recommended;
          const checked = answers ? answers[i].selected.includes(n) : recommended;
          return `<label class="choice-opt"><input type="${q.multi ? 'checkbox' : 'radio'}" name="choice-${id}-${i}" value="${n}" ${checked ? 'checked' : ''}>
            <span>${esc(o.label)} ${recommended ? '<span class="choice-tag">推荐</span>' : ''}
            ${o.description ? '<small>' + esc(o.description) + '</small>' : ''}</span></label>`;
        }).join('')}
        <div class="choice-custom-wrap"><input type="text" aria-label="其他 / 补充说明" placeholder="其他 / 补充说明">
          ${answers ? '' : '<button type="button">清除选择</button>'}</div>
      </fieldset>`).join('') +
      '<footer><button type="button" class="primary">确认并发送</button><button type="button">填入输入框微调</button></footer>';
    const groups = Array.from(card.querySelectorAll('fieldset'));
    const status = card.querySelector('.choice-status');
    const footer = card.querySelector('footer');
    const buttons = footer.querySelectorAll('button');
    status.textContent = '共 ' + questions.length + ' 项';
    function settle() {
      status.textContent = '已提交';
      groups.forEach((group, i) => {
        group.querySelector('input[type=text]').value = model.answers[i].note;
        group.disabled = true;
        group.querySelector('button')?.remove();
      });
      footer.textContent = '已提交选择';
    }
    function read() {
      return groups.map(group => ({
        selected: Array.from(group.querySelectorAll('input:checked'), input => Number(input.value)),
        note: group.querySelector('input[type=text]').value.trim()
      }));
    }
    function validate() {
      const disabled = !format(questions, read());
      buttons.forEach(button => { button.disabled = disabled; });
    }
    if (answers) settle();
    else {
      card.addEventListener('input', validate);
      groups.forEach(group => group.querySelector('button').addEventListener('click', () => {
        group.querySelectorAll('input:checked').forEach(input => { input.checked = false; });
        group.querySelector('input[type=text]').focus();
        validate();
      }));
      validate();
      buttons.forEach((button, index) => button.addEventListener('click', () => {
        const values = read();
        const text = format(questions, values);
        if (!model.answers && text) act(text, index === 0, () => {
          model.answers = values;
          settle();
        });
      }));
    }
    parent.appendChild(card);
  }

  window.AcpChoices = { parse, proposal, mount };
})();
