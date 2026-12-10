# Changelog

## 0.3.0 (10 Dec 2026)

Models on your own computer (LM Studio, Ollama, any OpenAI-compatible server), after a report from a Gemma user on LM Studio.

- Tool calls written as text now work (own-provider path only; OpenRouter models return real tool calls and are left alone). Many local models answer with the call in their text instead of using the tool interface, so Rimling chatted but never acted. Rimling now recognises Hermes `<tool_call>` blocks, LM Studio `[TOOL_REQUEST]`, Mistral `[TOOL_CALLS]`, Llama `<|python_tag|>`, Gemma/Python `tool_code` blocks (`name(key=value)`) and plain JSON calls, but only when they name a tool Rimling offered. They run as real tool calls, under the same permissions and approval cards, and are hidden from the chat. Prose and JSON that do not name an offered tool stay text. The tool results go back to the model as plain text, which every chat template accepts.
- "Your model never acts": if a model on the own-provider path uses no tool in three turns in a row in which an action was clearly expected (its answer holds a tool call Rimling could not run or names one of Rimling's tools, you accepted a help offer, or an autopilot cycle had to act: start or defence), Rimling says so once per session, with advice on tool-capable models. Greetings, questions and quiet autopilot cycles never count; a tool call resets the count.
- "Test connection" on the own-provider path now also checks tools within the same single request (one dummy tool, nothing in the game is touched): "Tools: OK", "wrote the call as text, Rimling understands it", or "did not call the test tool: Rimling will chat but not act". A server that refuses tools gets its own sentence.
- Context check for LM Studio and Ollama on this computer (best effort, 127.0.0.1 only): Rimling reads the loaded context length and the reported tool support, plans its requests within the context a loaded model really has (a model that is not loaded yet counts as unknown, so the request is still sent and loads it; for such an Ollama model the settings only show a hint about Ollama's small default), and warns in the settings and in Test connection when it is smaller than Rimling needs (about 28,000 to 32,000 tokens; instructions and tools alone are about 6,000 in chat and 11,000 on autopilot, so 32k is the recommended minimum). It says where to raise it (LM Studio load settings, Ollama settings or `OLLAMA_CONTEXT_LENGTH`).
- When the server rejects a request as too long, the chat and the autopilot now say that in plain words instead of a general error with "retry in 30 s".
- README: new section "Using a model on your own computer (LM Studio / Ollama)".
- New texts in all 14 languages.

## 0.2.1 (6 Dec 2026)

- A manual "Program path" for a subscription program (Codex, Claude Code, ...) that points at a folder or file that no longer exists is no longer ignored in silence. Rimling still falls back to finding the program itself, but now says so in the status line and in the settings ("The path you entered for ... no longer exists. Rimling ignored it and is using the program it found instead."), shows the same note in the setup assistant, and offers a "Clear path" button. Nothing is cleared without you clicking it.
- On Windows, a path into an old versioned Microsoft Store install folder is flagged when a newer version sits next to it.
- Windows: Rimling now also looks for the Microsoft Store install of Codex and for its app alias (`%LOCALAPPDATA%\Microsoft\WindowsApps\codex.exe`). The exact Store folder layout has not been verified on a Windows machine yet; if Rimling still cannot find Codex, enter the path to `codex.exe` by hand and tell us where it was.
- The support report shows only whether the path is none, ok, missing or stale (never the path itself).
- New texts in all 14 languages.

## 0.2.0 (28 Sep 2026)

See [UPDATE_0.2.0.md](UPDATE_0.2.0.md) (German).
