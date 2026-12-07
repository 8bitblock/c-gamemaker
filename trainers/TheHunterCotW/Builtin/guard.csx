#r "trainer-helper:{{HELPER}}"
using System.Globalization;

Cancellation.ThrowIfCancellationRequested();
var game = new {{GAME_CLASS}}(Api);
