# How-to guides

Each guide solves one task, from a new project to something that runs. The first four start with the way that needs no code, using [ready-made behaviours](../gameplay.md), and then show the same thing with your own code to paste. If you haven't made a project yet, start with [Getting started](../getting-started.md).

| Guide | What you'll have at the end |
|---|---|
| [A third-person character](third-person-character.md) | A player you walk, run and jump with, and a camera that follows |
| [An enemy that patrols and chases](patrolling-enemy.md) | An enemy that walks around, notices you, chases you and searches when it loses you |
| [Health, damage and a hit reaction](health-and-damage.md) | A punch that hurts, with a flash, a damage number and a moment of frozen time |
| [Pick up an item and show it in the HUD](pick-up-items.md) | Coins to collect and a counter on screen |
| [A main menu and a pause menu](menus.md) | Play, Quit, Resume and Quit to menu, with mouse, keys and gamepad |
| [Save and load progress](save-and-load.md) | F5 and F9 that bring back the level, the position and the items |
| [Import a model with animations](animated-model.md) | A robot that idles, walks, runs and jumps in place of a capsule |
| [Build a small forest](small-forest.md) | Terrain, trees, grass, wind, shadows and mist |
| [A day and night cycle](day-and-night.md) | A sun that rises and sets, a sky that follows, lamps that come on at night |
| [Find out why a scene is slow](slow-scene.md) | The number to look at, and the setting to change |
| [Add a second player over the network](second-player.md) | Two players in one game, and an action both of them see |
| [Publish a build for Windows and Linux](publish-a-build.md) | Folders you can zip and send |

## How they fit together

The guides from the character to the slow scene share one 3D project called `MyGame`, so you can follow them in order. Every guide but the first says which earlier ones it needs. Create the project in YetiEditor (**New project**, template **3D**, name `MyGame`) or with:

```sh
dotnet new yeti-3d -n MyGame --YetiSource /path/to/Yeti/src
```

In all of them:

- **With your own code** in one guide builds on **With your own code** in the earlier ones, and so do the guides after the fourth.
- Files for `MyGame.Shared` are gameplay: they also run in the editor's Play mode and on a server. Files for `MyGame.Client` are what a player sees and hears.
- Shared code ends in a plugin you add in `MyGamePlugin.Build`. In the 3D template that method is one line; give it a body:

  ```text
  public void Build(App app)
  {
      app.AddSystem(Phase.FixedUpdate, new SpinSystem());   // the template's
      app.AddPlugin<PlayerPlugin>();                        // yours
  }
  ```

- Client code ends in a plugin you add in `MyGame.Client/Program.cs`, right after `.AddPlugin<MyGamePlugin>()`.
- After a change to shared code, press **Ctrl+R** in YetiEditor. To see client code, use **Build & Run**: the editor doesn't run your client.
