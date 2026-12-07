'use strict';
(() => {
  function render(el, method) {
    const parameters = method?.parameters;
    const panel = el('section', { class: 'method-arguments', ariaLabel: 'Function arguments' },
      el('h4', {}, 'Arguments'));
    if (!Array.isArray(parameters)) {
      panel.append(el('p', { class: 'muted' }, 'Argument information unavailable.'));
    } else if (parameters.length === 0) {
      panel.append(el('p', {}, 'No arguments.'));
    } else {
      const list = el('ol', { class: 'method-parameter-list' });
      parameters.forEach((parameter, i) => {
        const type = [parameter.modifier, parameter.type].filter(Boolean).join(' ');
        const definition = el('div', { class: 'method-parameter-definition' },
          el('code', { class: 'method-parameter-name' }, parameter.name || `Argument ${i + 1}`),
          el('code', { class: 'method-parameter-type' }, type || 'Type unspecified'));
        if (parameter.defaultValue != null) {
          definition.append(el('span', { class: 'method-parameter-default' }, 'Default ', el('code', {}, parameter.defaultValue)));
        } else if (parameter.optional) {
          definition.append(el('span', { class: 'method-parameter-default' }, 'Optional'));
        }
        list.append(el('li', {}, definition));
      });
      panel.append(list);
    }
    panel.append(el('div', { class: 'method-return' }, el('h4', {}, 'Returns'),
      method?.returnType ? el('code', {}, method.returnType) : el('span', { class: 'muted' }, 'Return type unavailable.')));
    return panel;
  }
  window.MakerMethodArguments = { render };
})();
