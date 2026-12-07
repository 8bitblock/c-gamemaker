#r "trainer-helper:{{HELPER}}"
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;

Cancellation.ThrowIfCancellationRequested();
var game = new {{GAME_CLASS}}(Api);
