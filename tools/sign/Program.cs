// <app> <installer> <version> <key.pem> <out.json>: writes {app, version, sha256, size, signature}.
// Exit 3: that key isn't the one PCs trust. Exit 2: wrong arguments.
using System.Text.Json.Nodes;
using Meditech.Updates;

if (args.Length != 5) { Console.Error.WriteLine("usage: <app> <installer> <version> <key.pem> <out.json>"); return 2; }
var (app, file, version, key, outJson) = (args[0], args[1], Version.Parse(args[2]).ToString(3), args[3], args[4]);
if (UpdateSigning.Sign(app, file, version, key) is not { } s) { Console.Error.WriteLine($"{key} isn't the key PCs trust."); return 3; }
if (!UpdateSigning.Verify(app, version, s.Sha256, s.Signature)) { Console.Error.WriteLine("Signature didn't verify."); return 4; }
File.WriteAllText(outJson, new JsonObject { ["app"] = app, ["version"] = version, ["sha256"] = s.Sha256, ["size"] = s.Size, ["signature"] = s.Signature }.ToJsonString());
return 0;
