'use strict';
(() => {
  // Monaco treats these characters specially even inside a placeholder's default text.
  const escapeSnippet = text => text.replace(/[$}\\]/g, '\\$&');
  const commentText = text => text.replace(/\*\//g, '* /').replace(/[\r\n\u0085\u2028\u2029]/g, ' ');

  function insert(editor, range, method, binding, openEditor) {
    const controller = editor.getContribution('snippetController2');
    if (!controller) throw new Error('The script editor could not open its snippet controls.');
    if (!Array.isArray(method.parameters)) throw new Error('Argument information is unavailable for this method.');
    const sessionCall = binding.kind === 'project';
    const callable = binding.kind === 'helper' || sessionCall;
    let target, parameters;
    if (callable) {
      if (!binding.callTarget || !Array.isArray(binding.parameters) ||
          binding.parameters.length !== method.parameters.length)
        throw new Error('The helper signature does not match this overload. Refresh the method catalog.');
      target = (sessionCall ? 'await ' : '') + binding.callTarget;
      parameters = binding.parameters;
    } else {
      if (binding.kind !== 'reference') throw new Error('Maker could not resolve this method for insertion.');
      target = '/* ' + commentText([method.owner, method.name].filter(Boolean).join('.'));
      parameters = method.parameters;
    }
    const argumentsText = parameters.map((parameter, index) => {
      const value = parameter.defaultValue ?? (parameter.name || 'arg' + (index + 1));
      const modifier = parameter.modifier === 'ref readonly' ? 'in' : parameter.modifier;
      const prefix = callable && ['ref', 'out', 'in'].includes(modifier) ? modifier + ' ' : '';
      const slot = '${' + (index + 1) + ':' + escapeSnippet(callable ? value : commentText(value)) + '}';
      if (callable && binding.overloaded && !prefix && parameter.type)
        return '(' + escapeSnippet(parameter.type) + ')(' + slot + ')';
      return prefix + slot;
    });
    const call = escapeSnippet(target) + '(' + argumentsText.join(', ') + ');' + (callable ? '' : ' */') + '$0';
    const edits = [{ range, template: call }];
    if (callable && binding.reference) {
      const valid = sessionCall ? binding.reference === '#r "YomiMakerClient.dll"' : /^#r "trainer-helper:[a-f0-9]{64}"$/i.test(binding.reference);
      if (!valid) throw new Error('Invalid project reference.');
    }
    openEditor?.();
    if (callable && binding.reference) {
      const header = escapeSnippet(binding.reference) + editor.getModel().getEOL();
      if (range.startLineNumber === 1 && range.startColumn === 1) edits[0].template = header + call;
      else edits.unshift({ range: new monaco.Range(1, 1, 1, 1), template: header, keepWhitespace: true });
    }
    controller.cancel();
    editor.focus();
    controller.insert(edits);
  }
  window.MakerNetworkSnippets = { insert };
})();
