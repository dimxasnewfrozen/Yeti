# Dialogue

Yeti's dialogue support is a **runtime and a file format**: a graph of lines, choices, branches and events stored as a data asset, a small expression language for conditions, variables that save with the game, and a runner that plays conversations. What the characters say, what the UI looks like and what choices do in the world belong to your game.

In YetiEditor, open **Packages** and add **Dialogue** ([Packages](editor.md#packages)). It brings three packages:

| Package | What's in it | Where it runs |
|---|---|---|
| `Yeti.Dialogue` | The asset, expressions, variables and saves, the runner, validation, a text importer | Anywhere, servers included (it only needs Core) |
| `Yeti.Dialogue.Client` | A default dialogue box and world-space speech bubbles, on the game UI | Clients |
| `Yeti.Dialogue.Editor` | The Dialogue panel: a node canvas, validation and a play-from-node preview | The editor, in Debug builds |

The Sandbox3D sample shows it: run it with `--dialogue-demo`, walk up to the robot and press E (gamepad Y). Add `--editor --dialogue-panel` to open its conversation in the Dialogue panel.

> [!TIP]
> With the **Gameplay** package, no code is needed: [Talking and quests](gameplay.md#talking-and-quests). [Build Forest, chapter 5](build-forest/5-quest.md) makes a quest step by step.

## Quick start

If you added Dialogue in the Packages panel, leave out the `AddPlugin` lines here. The dialogue box's look and the text speed are in the form there.

```csharp
using Yeti;
using Yeti.Assets;
using Yeti.Dialogue;
using Yeti.Interaction;

app.AddPlugin(new DialoguePlugin());     // the runner, variables and functions (headless)
app.AddPlugin(new DialogueUiPlugin());   // client only: the dialogue box and speech bubbles
#if DEBUG
app.AddPlugin(new Yeti.Dialogue.Editor.DialogueEditorPlugin()); // after EditorPlugin: Window > Dialogue
#endif

// Later, when the player talks to the robot (an InteractEvent, say):
var talk = app.Resources.Get<DataAssets>().LoadNow<DialogueAsset>("talk/robot.dialogue.data.json");
var people = new DialogueParticipants().Add("player", "hero", player).Add("npc", "robot", robot);
var session = app.Resources.Get<DialogueRunner>().Start(talk, participants: people);
app.Resources.Get<DialogueBox>().Show(session);
```

`Start` runs the conversation to its first line or choice at once. The box shows it and handles input; your code reacts to the conversation's events.

## The asset

A dialogue is a data asset (see [Scripts and data assets](scripts-and-data-assets.md)) named `<name>.dialogue.data.json`. It holds a list of **nodes**, each with an id that other nodes name as their target, plus optional variable declarations:

```json
{
  "type": "yeti.dialogue",
  "version": 1,
  "data": {
    "Start": "start",
    "Variables": [
      { "Name": "gear_quest", "Scope": "Global", "Default": "false", "Description": "Agreed to find the gear." }
    ],
    "Nodes": [
      { "Id": "start", "Kind": "Branch", "Cases": [ { "Condition": "gear_quest", "Target": "again" } ], "Next": "hello" },
      { "Id": "hello", "Kind": "Line", "Speaker": "npc", "Text": "I lost my <color=gold>golden gear</color>. Help?", "Animation": "wave", "Next": "ask" },
      { "Id": "ask", "Kind": "Choice", "Options": [ { "Text": "Sure.", "Set": "gear_quest = true", "Target": "thanks" }, { "Text": "Not now." } ], "Next": "bye" },
      { "Id": "thanks", "Kind": "Event", "Event": "quest_started", "Parameters": [ "\"golden_gear\"" ], "Next": "end" },
      { "Id": "bye", "Kind": "Line", "Speaker": "npc", "Text": "Beep.", "Next": "end" },
      { "Id": "again", "Kind": "Line", "Speaker": "npc", "Key": "robot.again", "Text": "Any luck?", "Next": "end" },
      { "Id": "end", "Kind": "End" }
    ]
  }
}
```

| Kind | Uses | What it does |
|---|---|---|
| `Line` | `Speaker`, `Text` or `Key`, `Audio`, `Portrait`, `Animation`, `Next` | Shows a line and waits for `Advance`, then goes to `Next` (none ends) |
| `Choice` | `Options` (each: `Text`/`Key`, `Condition`, `Set`, `Target`, `ShowUnavailable`), optional prompt (`Speaker`, `Text`/`Key`), `Next` | Offers the options whose condition holds and waits for `Choose(i)`. An option without a target goes to `Next`; so does the node when no option is available |
| `Branch` | `Cases` (each: `Condition`, `Target`), `Next` | Goes to the first case that holds, else to `Next` |
| `Event` | `Event`, `Parameters` (expressions), `Wait`, `Next` | Raises a named event to game code, then goes on (with `Wait`, waits for `Advance` first) |
| `SetVariable` | `Set`, `Next` | Runs assignments such as `global.met = true; local.tries += 1` |
| `Jump` | `Next` | Goes to another node |
| `End` | | Ends the conversation |

- **Text** may use rich text markup ([Game UI](ui.md#rich-text)) and `{variable}` placeholders, which show a variable's value (`{gold}`, `{npc.trust}`; `{{` and `}}` are braces).
- **`Audio`, `Portrait`, `Animation`** are plain strings handed to your game with the line. The dialogue package doesn't load or play them.
- **`Speaker`** is a role of the conversation (`npc`, `player`) or an actor id.
- **`Entry`** marks a node that game code starts conversations at, so validation doesn't report it as unreachable. **`Comment`** is a note for writers.
- Leave a field out and it takes its default. The editor writes **one node per line** and leaves out default fields, so files diff and merge well. `DialogueAsset.ToJson()` and `Save(assets, path)` write that form. The data asset loader also reads the longer form `DataAssets.Save` writes.

### Writing in plain text

Writers who'd rather type than click can import a Yarn-like text format with `DialogueScript.Import(text)`, or with **Import text** in the Dialogue panel. The import is one-way: it produces an asset to keep editing.

```text
<<declare global.met_robot = false>>
== start
robot: Hello there! #robot.hello
* Who are you? -> who
* I can help. -> help <<if !global.met_robot>> <<set global.met_robot = true>>
* Bye.
robot: Safe travels.
<<end>>
== who
robot: A robot. Obviously.
-> start
== help entry
<<event give_quest "gear", 1>>
<<if global.gold > 10 -> rich>>
<<else -> start>>
```

| Text | Meaning |
|---|---|
| `== id` | Starts a section. Its statements run in order; the first one's node is `id`, the rest `id.2`, `id.3` and so on. `== id entry` marks it an entry point |
| `speaker: text #key` | A line, with an optional localization key. Without `word:` the line is narration |
| `* text -> id <<if c>> <<set a>> #key` | An option. Consecutive options form one choice; an option without `->` goes on after the choice |
| `-> id` | Jump |
| `<<set …>>`, `<<event name p, …>>`, `<<wait name p, …>>`, `<<end>>` | Assignments, an event, an event that waits, the end |
| `<<if c -> id>>` … `<<else -> id>>` | A branch |
| `<<declare global.x = literal>>` | A variable declaration (`global`, `local` or `actor`) |

## Expressions

Conditions, assignments and event parameters use a small, safe expression language. Each expression is parsed once, when a conversation first starts on the asset, into a small stack program. Evaluating it allocates nothing, except when `+` joins strings.

| | |
|---|---|
| Values | `true`, `false`, ints (`3`), floats (`1.5`, `2e3`), strings (`"text"` or `'text'`, with `\n \t \\ \" \'`), `none` |
| Operators, loosest first | `\|\|` `or` · `&&` `and` · `==` `!=` · `<` `<=` `>` `>=` · `+` `-` · `*` `/` `%` · `!` `not` and unary `-` |
| Variables | `name` or `prefix.name` (see [Variables](#variables-and-saves)) |
| Calls | `name(args)`, functions registered in `DialogueFunctions` |
| Assignments | `x = 1; y += 2; z -= 1; w *= 2; v /= 2` (in `Set` fields only) |

**Types.** An int op an int gives an int (`/` truncates). With a float, the result is a float. `+` with a string joins text. Comparisons work on numbers, and on two strings (ordinally). `==` compares by value: `2 == 2.0` is true, and a different type is simply unequal. `&&`, `||` and `!` use truthiness and give bools: none, `false`, `0` and `""` are false. `&&` and `||` short-circuit.

**Errors.** A syntax error is found when the asset compiles. It is logged, reported by validation and shown under the field in the editor, and the broken condition counts as false. An evaluation error (`true + 1`, `1 / 0`, an unknown function, a variable that's unset and so `none`) makes its condition false, or skips its assignment. Either way the message goes to `DialogueSession.LastError` and the log, and the conversation goes on.

**Safety.** An expression can only read and write dialogue variables and call functions you registered by name. There is no member access, indexing, reflection, loop or code loading. Parsing is bounded too: `DialogueExpression.MaxLength` is 4096 characters, `MaxDepth` is 64 levels of nesting and `MaxArguments` is 16.

**Functions.** The built-in functions are `min`, `max`, `abs`, `floor`, `round`, `random(min, max)` and `visited("node")`. `random` uses the conversation's seeded generator. `visited` counts how many times this conversation entered a node. Your game adds its own:

```csharp
var functions = app.Resources.Get<DialogueFunctions>();
functions.Register("has_item", (args, session) => inventory.Contains(args[0].AsString ?? ""), minArgs: 1, maxArgs: 1);
functions.Register("gold", (args, session) => player.Gold, minArgs: 0, maxArgs: 0);
// In the asset: "Condition": "has_item(\"key\") && gold() >= 10"
```

Throw `ArgumentException` for bad arguments; the call then becomes an evaluation error. You can test an expression from code with `DialogueExpression.Parse(text).Evaluate(variables)`. To ask a condition anywhere in the game, use `runner.Holds("quest == 1")`: a name without a prefix is a global variable there, one that was never set is 0, and asking every frame allocates nothing.

## Variables and saves

| Scope | Written as | Lives in | Saved by `DialogueVariables.Capture` |
|---|---|---|---|
| Conversation | `local.x` | its `DialogueSession`, gone when it ends | no |
| Actor | `speaker.x`, `npc.x` (a role), `robot.x` (an actor id) | `DialogueVariables`, per actor id | yes |
| Global | `global.x` | `DialogueVariables` | yes |

- **Unprefixed names** take the scope the asset declares for them in `Variables`. An undeclared name is conversation-local. A declared actor variable needs a prefix to say whose it is.
- **Defaults.** A declaration's `Default` is a literal (`false`, `0`, `1.5`, `"none"`). It is what the variable reads as while unset, in that asset. An undeclared unset variable reads as `none`.
- **Prefixes.** `speaker` is the current line's speaker. A role maps to its participant's actor id. Any other prefix is taken as an actor id.
- **Setting `none`** removes a variable.

Game code reads and writes the same store, and saves it through `SaveGames`. Quests are your code; their flags can live here:

```csharp
var vars = app.Resources.Get<DialogueVariables>();
vars.SetGlobal("gear_found", true);
if (vars.GetGlobal("gear_quest").AsBool) { /* the player accepted */ }
var trust = vars.GetActor("robot", "trust").AsInt;

// Its own save slot...
var saves = app.Resources.Get<Yeti.Persistence.SaveGames>();
vars.Save(saves, "dialogue");
vars.Load(saves, "dialogue");
// ...or a field of your save object (DialogueSaveData is plain JSON).
saves.Save("slot1", new MySave { Dialogue = vars.Capture() });
if (saves.TryLoad<MySave>("slot1", out var save)) vars.Restore(save.Dialogue!);
```

The saved JSON uses plain values. A float is always written with a decimal point, so `2.0` reads back as a float, not an int:

```json
{ "Version": 1, "Globals": { "gear_quest": true, "ratio": 2.0 }, "Actors": { "robot": { "trust": 1 } } }
```

## The runner

`DialogueRunner.Start(asset, startNode, participants, seed)` starts a `DialogueSession`. A session waits at lines, at choices, and at events marked to wait. Everything in between runs at once.

```csharp
var runner = app.Resources.Get<DialogueRunner>();
var session = runner.Start(talk, participants: people);

switch (session.State)
{
    case DialogueState.Line:
        Show(session.Line.Speaker, session.Line.Text); // also .Actor, .Entity, .Audio, .Portrait, .Animation, .Key
        if (submitPressed) session.Advance();
        break;
    case DialogueState.Choices:
        foreach (var choice in session.Choices) ShowOption(choice.Text, choice.IsAvailable);
        if (picked >= 0) session.Choose(picked);
        break;
    case DialogueState.Waiting: // an event node with Wait: the game says when to go on
        if (cutsceneDone) session.Advance();
        break;
    case DialogueState.Ended:   // session.EndReason: Finished, Stopped or Error
        break;
}
```

- **Calls that don't fit the state return false.** Examples are `Advance` while choosing, `Choose` on an unavailable option, and anything after the end. They never throw, so input code can call them freely.
- **`session.Line`** keeps the last line shown, so a box can show it with the choices. A choice node with its own prompt text replaces it.
- **Participants** map the roles the asset uses to actor ids (whose actor variables they use) and to entities (whose scripts get the events). Without participants, speakers are taken as actor ids.
- **Several sessions run at once**, each with its own locals and generator: barks next to a main conversation, or one per player on a server. Use `session.Tag` to tell them apart. `runner.Sessions` lists them; ended sessions are dropped at the next frame.
- **Determinism.** Sessions only move when you call them, never read the clock, and seed `random()` from `Start`'s `seed`. The same calls give the same conversation everywhere.
- **Graph errors end the conversation** with `DialogueEndReason.Error`: a target that names no node, or more than `DialogueConfig.MaxStepsPerAdvance` nodes without a line, choice or waiting event (a loop). `LastError` says which.

| `DialogueConfig` setting | Default | What it does |
|---|---|---|
| `MaxStepsPerAdvance` | 1000 | The most nodes one call may run before it waits |
| `RaiseToScripts` | true | Whether events go to the participants' scripts |
| `FollowHotReload` | true | Whether running sessions follow asset reloads |
| `UpdateOrder` | `SystemOrder.Engine + 60` | Where the runner's per-frame update runs in `First` |

`DialoguePlugin` uses a `DialogueVariables` or `DialogueFunctions` you inserted into `app.Resources` before adding it.

## Events

Every line shown, set of choices shown, event node and end is reported twice, at the moment it happens. It goes into the runner's event list, and it is raised to the scripts of the participants' entities through `ScriptRunner.Raise`.

**The read rule.** Conversations advance whenever the game calls them, which is often late in a frame: a click on a choice in `RenderUI`, a timer in `PostUpdate`. So a system that reads events keeps a `DialogueEventCursor` and calls `runner.ReadEvents(ref cursor)` once per frame, in any phase. It gets every event it hasn't seen, exactly once: the runner keeps last frame's events until its update in the next frame's `First`, so an event raised after the reader ran shows up in its next read.

`runner.Events` is simpler but narrower: it holds this frame's events, from `First` on. A reader of `Events` misses anything raised after it ran in the previous frame, so use it only when every advance happens earlier in the frame than the reader.

```csharp
// A system (keep the cursor in a field):
foreach (var e in runner.ReadEvents(ref cursor))
{
    if (e.Kind == DialogueEventKind.Event && e.Name == "quest_started")
        quests.Start(e.Parameters[0].AsString!);              // what an event does is your game's
    if (e.Kind == DialogueEventKind.LineShown && e.Session.Line.Animation == "wave")
        e.Session.Line.Entity.SetAnimationTrigger("wave");
}

// A script on the NPC:
public sealed class RobotVoice : Script, IScriptHandler<DialogueEvent>
{
    public void OnEvent(in DialogueEvent e)
    {
        if (e.Kind == DialogueEventKind.LineShown && e.Session.Line.Audio is { } clip) { /* play the voice line */ }
    }
}
```

| `DialogueEventKind` | Read |
|---|---|
| `LineShown` | `e.Session.Line` |
| `ChoicesShown` | `e.Session.Choices` |
| `Event` | `e.Name`, `e.Parameters` (valid while the runner keeps the event: until its second update after it) |
| `Ended` | `e.EndReason` |

## Presentation

`DialogueUiPlugin` (in `Yeti.Dialogue.Client`) adds two building blocks made of ordinary UI entities. Both are optional: restyle them, or leave the plugin out and draw dialogue your own way from the session and its events.

### The dialogue box

`DialogueBox.Show(session)` shows a conversation at the bottom of the screen. It has the speaker's name, the line in rich text with a typewriter effect, and the choices as buttons above it.

- **Input.** Mouse, keys and gamepads all work through the game UI. While a line shows, the box has focus. `ui.submit` (Enter, Space, gamepad A) or a click first finishes the typewriter, then advances. When choices appear, the first available one takes focus; `ui.navigate` moves between them and `ui.submit` picks one. Unavailable options show greyed out and can't be picked. The box never advances a session that is waiting on an event.
- **Speaker names** come from `DialogueBoxStyle.SpeakerName`. By default it uses the `Localizer` string `speaker.<speaker>` if there is one, else the speaker as written.
- **Replace what input does** with `box.AdvanceHandler` and `box.ChooseHandler`, for example to send a choice to a server (below).
- **The button that starts a conversation leads through it**, too: `AdvanceAction`, by default the action `interact`.
- **Code without a screen** starts conversations with `runner.Present(session)`, which shows them in the box (or in what you put into `runner.Presenter`).
- **Its entities** (`Canvas`, `Panel`, `SpeakerLabel`, `TextLabel`, `ChoiceList`, `ChoiceButtons`) are yours to restyle after the box first shows.

| `DialogueBoxStyle` | Default |
|---|---|
| `CharactersPerSecond` (0: no typewriter) | 45 |
| `UseUnscaledTime` (keeps typing while paused) | true |
| `CanvasOrder` | 100 |
| `Size`, `BottomMargin`, `Padding` | 900×200, 24, 20 (layout units on a 1280×720 canvas) |
| `TextSize`, `SpeakerSize`, `ChoiceTextSize`, `ChoiceSize`, `ChoiceSpacing` | 26, 24, 22, 560×44, 8 |
| `Background`, `TextColor`, `SpeakerColor`, `UnavailableColor`, `ChoiceButton`, `Font` | a dark theme, the built-in font |
| `CloseWhenEnded` | true |

The typewriter keeps the whole line in its `UiText` and sets `UiText.MaxVisibleCharacters`, so the line is laid out (wrapped and aligned) once and revealing allocates nothing. Tags count as no characters and an icon as one, like `DialogueText.VisibleLength`. `DialogueText.Reveal` still cuts the markup after N visible characters, for your own presentations.

### Speech bubbles

`SpeechBubbles` pins rich text above entities with a `UiWorldAnchor`. The bubbles scale and fade with distance, and each speaker has one bubble that new text replaces.

```csharp
var bubbles = app.Resources.Get<SpeechBubbles>();
bubbles.Show(guard, "Halt!");                      // for SpeechBubbleStyle.Duration("Halt!") seconds
var bark = runner.Start(barkAsset, participants: new DialogueParticipants().Add("guard", "guard", guard));
bubbles.Play(bark);                                // each line over its speaker, advancing on its own
```

`Play` shows each line over its speaker's entity, skipping lines whose speaker has no entity. Each line stays for its duration: `max(MinSeconds, characters × SecondsPerCharacter)`, by default 1.5 s and 0.06 s per character. Choices pick the first available option. Bubble entities are reused. Which NPC barks when, and hiding bubbles behind walls (`UiWorldSpace.Occlusion`), are the game's.

## Localization

Give a line or an option a `Key` and, when the app has a `Localizer` ([Localization](localization.md)), the key's string replaces the text. The text stays as the fallback, used when no locale has the key. Placeholders work in localized strings too (`"Hallo, {player.name}!"`). When the locale switches or a table reloads, running sessions re-read what they show (their `Version` grows) and the box redraws.

The editor's **Localized** toggle fills in a key (`<asset>.<node>`, plus `.<n>` for options) and previews the current locale's string. Validation reports keys missing from the current locale, or from each string table you pass in `DialogueValidationOptions.StringTables`.

## Hot reload

Save a `.dialogue.data.json` while the game runs (or edit it in the Dialogue panel), and running sessions follow it:

- A session keeps its place **by node id**. The current line or choices are re-read from the new version at once, with conditions re-evaluated. The next `Advance` follows the new links.
- If the current node **changed kind**, it runs again as its new kind.
- If the current node **was removed**, the session ends with `DialogueEndReason.Error`.

Sessions started from a `DialogueAsset` object rather than a handle don't follow reloads. After changing an asset in place in code, call `runner.Invalidate(asset)`.

## Validation

`DialogueValidator.Validate(asset, options)` (or `runner.Validate(asset)`, with the runner's functions, variables and localizer) returns a list of issues. The Dialogue panel shows the same list, and tests and build steps can run it.

| Issue | Severity |
|---|---|
| `SyntaxError`: an expression doesn't parse, or a default isn't a literal | Error |
| `DanglingTarget`: a target, `Next` or `Start` names no node | Error |
| `BadId`: a node without an id, or a duplicate id or variable | Error (duplicate variable: warning) |
| `UnknownFunction`: a call to an unregistered function | Error |
| `UnreachableNode`: nothing leads there from the start or an entry node | Warning |
| `UnknownVariable`: read, but never declared, assigned in the asset, known to the game (`KnownVariables`, `global.x` or `*.x`) or set | Warning |
| `MissingLocalizationKey` | Warning |
| `Incomplete`: a line without text, a choice without options, and so on | Warning |

## The Dialogue panel

Open **Window > Dialogue**. It is there once you add Dialogue in the Packages panel; in code, add `DialogueEditorPlugin` after `EditorPlugin`, in Debug builds. `new DialogueEditorPlugin(open: true, asset: "talk/robot.dialogue.data.json")` opens it on an asset at startup.

- **Files.** Select somebody with a `Talk` component, and their conversation opens; without one, **New** makes it and gives it to them. Or pick an asset from the list, type a name and **Open** or **New**, or **Import text...** from a `.dialogue.txt`. For a component of your own, fill in the `DialogueOwners` resource from an [editor extension](extending-yeti.md). **Save** writes the asset (one node per line) and a layout sidecar, `<name>.dialogue.layout.json`, that holds the node positions. **Revert** reloads both.
- **The canvas.** Right-click empty space to add a node. Drag a node to move it. Drag from one of its outputs (an option, a case, next) onto a node to connect them; drop on empty space to create a node already connected. Right-click a node to set it as the start, mark it an entry, play from it or delete it. Right-click an output to disconnect it. Middle-drag pans and the wheel zooms. Nodes with errors have a red outline; the node the preview is on has a green one.
- **The Node tab** edits the selected node. Text has a **Localized** key toggle. Conditions and assignments show their syntax error under the field, with a caret at the spot. Options and cases can be added, reordered and removed. Targets are picked from a list.
- **The Variables tab** edits the declarations (name, scope, default, note) and shows the running game's values.
- **The Issues tab** lists the validation results; **Go** selects the node.
- **The Preview tab** plays the conversation from the start or the selected node, inside the editor: lines, choices (unavailable ones disabled), waiting events, a transcript and the variables. It uses its own variables, optionally a copy of the game's, and never writes back. It follows your edits as you make them.

Every edit is one undo step in the editor's history (`EditorContext.Execute`). Typing in a field merges into one step. A game running in the editor follows the edits too, as it would a hot reload.

## Servers and multiplayer

`Yeti.Dialogue` is headless, so a server can own the conversation: its flags, its conditions, and its events that change the world. A minimal pattern runs the session on the server and mirrors it on the client:

```csharp
// Server: run the session; after each change, send its state to the client that talks.
var session = runner.Start(talk, participants: people);
session.Tag = clientId;
Send(clientId, session.Capture());              // a DialogueSessionState: plain data (node, choices, locals)

// Client: one mirror session, moved to each state the server sends, shown in the box.
var mirror = runner.Resume(talk, firstState, people);
box.Show(mirror);
box.AdvanceHandler = s => { SendAdvance(); return true; };          // the server calls session.Advance()
box.ChooseHandler = (s, index) => { SendChoice(index); return true; }; // the server calls session.Choose(index)
// When the next state arrives:
mirror.Apply(nextState);                        // no nodes run, no events; the box redraws
```

`Resume` and `Apply` never run nodes or raise events, so the mirror has no side effects. The client resolves text in its own locale. The server's `DialogueSessionState` lists the options it offered (with their availability), because the conditions were evaluated with the server's variables. `Send…` stands for your game's messages ([Multiplayer](multiplayer.md)). `Capture` is also how you save a conversation in progress.

## Allocations

Advancing through lines and choices allocates nothing in steady state, as long as the text has no `{placeholders}`. That covers branches, assignments, conditions, function calls and the `Events` list; a test measures it. These allocate:

- Starting a session (the session object), and the first compile of an asset.
- Lines with `{placeholders}` (one string per line shown) and `+` on strings in expressions.
- Locale switches (re-resolved text).
- The editor panel, the preview and validation.

## Limits

- No visit counts across conversations. `visited()` counts within one conversation; store longer-lived counts in variables.
- No localized plural forms in lines. Format those with `Localizer.GetPlural` from an event handler, or show a count with `{placeholders}`.
- The text importer is one-way, and its format is small on purpose: no inline conditions inside lines, and no nested option blocks.
- Renaming a variable in the panel doesn't rewrite the expressions that use it. Validation reports them as unknown.

## See also

- [Combat and interaction](combat-and-interaction.md#interaction): finding the character to talk to.
- [Game UI](ui.md) and [Localization](localization.md).
- API: [DialogueRunner](xref:Yeti.Dialogue.DialogueRunner), [DialogueAsset](xref:Yeti.Dialogue.DialogueAsset), [DialogueVariables](xref:Yeti.Dialogue.DialogueVariables).
