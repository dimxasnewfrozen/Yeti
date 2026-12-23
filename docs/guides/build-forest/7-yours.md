# 7. Make it yours, and share it

**You'll have:** three ways to change what you were given (a value, a rule, a whole behaviour), a test that watches over your quest, and the game in a folder for Windows and one for Linux, ready to give away.

![The robot in the middle of its second jump](../../images/build-forest/yours-result.jpg)

**Time:** about 45 minutes. **Code:** three short classes and a test. **You need:** your project from [chapter 6](6-menus.md), or a copy of `samples/Forest/guide/chapter-6`.

You have used ready-made behaviours for everything so far. When your game needs something else, change as little as possible: first a value, then a rule, and only then a whole behaviour.

## 1. Change a value

When the robot is badly hurt, let it run faster. The speed is **Run speed** in **CharacterMover3D**, and a script can change it while you play.

1. Click **Player**, then **Add Script** and **Create script...** Name it `Adrenaline`, click **Create**, and then **Open It**.
2. Replace everything in the file with this, and save it:

   ```csharp
   using Yeti;
   using Yeti.Gameplay;
   using Yeti.Scripting;

   namespace Forest;

   /// <summary>Runs faster while badly hurt.</summary>
   public sealed class Adrenaline : Script
   {
       /// <summary>Health below this counts as badly hurt.</summary>
       public float Below = 30f;

       /// <summary>How many times as fast.</summary>
       public float Boost = 1.5f;

       private float _usual;

       /// <summary>Runs once, when the game starts.</summary>
       public override void OnStart() => _usual = Entity.Get<CharacterMover3D>().RunSpeed;

       /// <summary>Runs 60 times a second.</summary>
       public override void OnFixedUpdate()
       {
           var hurt = Entity.Get<Health>().Current < Below;
           Entity.Get<CharacterMover3D>().RunSpeed = hurt ? _usual * Boost : _usual;
       }
   }
   ```

`OnStart` remembers the speed you set in the Inspector. So you can still change it there.

This works with every component: what you see in the Inspector, a script can read and write.

## 2. Replace a rule

A second jump in the air isn't a value. But the mover doesn't decide by itself when somebody jumps: it asks a small class, `MoveRules3D`. Give it one of yours.

1. Choose **File > Open Project Folder**, and open the folder `Forest.Shared`. Your code is in it.
2. Make a new file there, `DoubleJump.cs`, with this:

   ```csharp
   using Yeti.Gameplay;

   namespace Forest;

   /// <summary>Everybody can jump once more in the air.</summary>
   public sealed class DoubleJump : MoveRules3D
   {
       /// <summary>Whether somebody jumps now.</summary>
       public override bool Jumps(in MoveStep3D step, ref CharacterMotion3D motion)
       {
           if (base.Jumps(step, ref motion)) return true;
           return step.Input.Jump && !step.Ground.IsGrounded && motion.Jumps < 2;
       }
   }
   ```

   `base.Jumps` is the usual rule. Only where it says no does yours have a say: the button was pressed, the feet are in the air, and it's the second jump at most.

3. Tell the game to use it. Open `ForestPlugin.cs` in the same folder. It is where your game is put together. Add a line at the top:

   ```csharp
   using Yeti.Gameplay;
   ```

   and replace the line that begins with `public void Build` with this:

   ```csharp
       public void Build(App app)
       {
           app.AddSystem(Phase.FixedUpdate, new SpinSystem());
           app.Resources.Insert<MoveRules3D>(new DoubleJump());
       }
   ```

4. Back in the editor, press **Ctrl+S** and then **Ctrl+R**. Press **Play**, start a new game, and press **Space** twice.

There are such rules for damage, doors, pickups, enemies and saving, too: [Replace one rule](../gameplay.md#replace-one-rule) lists them.

## 3. Swap a behaviour

Not every red robot has to be brave. One of them will run away from you.

1. Click the first **Enemy (copy)** in the Hierarchy: the one at the northern path.
2. In the Inspector, find **PatrolChase** and take the tick off **Enabled**. Now nothing tells this robot what to do.
3. Click **Add Script** and **Create script...** Name it `RunAway`, click **Create** and **Open It**, and replace everything with this:

   ```csharp
   using System.Numerics;
   using Yeti;
   using Yeti.Gameplay;
   using Yeti.Scripting;
   using Yeti.Transforms;

   namespace Forest;

   /// <summary>Runs away from somebody who comes near.</summary>
   public sealed class RunAway : Script
   {
       /// <summary>Whom it is afraid of.</summary>
       public Entity From;

       /// <summary>How near they may come, in meters.</summary>
       public float Distance = 10f;

       /// <summary>Runs 60 times a second.</summary>
       public override void OnFixedUpdate()
       {
           var away = Entity.WorldPosition() - From.WorldPosition();
           ref var input = ref Entity.Get<CharacterInput>();
           input.Move = away.Length() < Distance ? Vector2.Normalize(new Vector2(away.X, away.Z)) : Vector2.Zero;
           input.Run = true;
       }
   }
   ```

4. Save it, and press **Ctrl+R** in the editor. Click the same **Enemy (copy)**, and drag **Player** onto the field **From** of **RunAway**.
5. Press **Ctrl+S**, then **Play**, and go north.

`CharacterInput` is what a character wants to do. Your keys write it for the player, and **PatrolChase** for the enemies. Whoever writes it is in charge; the mover, the animations and the footsteps go on as before.

## 4. A test

By now a change in one place can break another. Did the quest survive? You could play it through each time. Or let the computer do it.

1. Choose **Game > Add Tests**. The editor makes a project for tests, with a first one in it: it starts your scene without a window and lets it run for a second.
2. Open `Forest.Tests/GameTests.cs` in your project's folder. Add these lines at the top:

   ```csharp
   using Yeti.Dialogue;
   using Yeti.Gameplay;
   using Yeti.Transforms;
   ```

   and this test after the first one, before the last `}`:

   ```csharp
       [Fact]
       public void The_gear_can_only_be_taken_once_R7_asked_for_it()
       {
           using var test = Start();
           var player = test.Find("Player");
           player.TeleportToWorld(test.Find("Golden gear").WorldPosition());

           test.Input.Tap("interact");
           test.StepSeconds(0.1);
           Assert.Equal(0, player.Get<Inventory>().Count("golden gear"));

           test.Get<DialogueVariables>().SetGlobal("quest", 1);
           test.StepSeconds(0.1);
           test.Input.Tap("interact");
           test.StepSeconds(0.1);
           Assert.Equal(1, player.Get<Inventory>().Count("golden gear"));
       }
   ```

3. Save it, and choose **Game > Run Tests**. The **Output** panel shows what happens, and after a while the toolbar says **All tests passed**.

![The result of the tests in the Output panel](../../images/build-forest/yours-1-tests.jpg)

The test does what you would: it stands beside the gear, presses the button, and looks into the bag. Then R-7 asks, and it tries again. Time only passes where it says `StepSeconds`, so it's always the same.

See what happens when something is wrong: clear the **Condition** of **UsableWhen** on **Golden gear**, press **Ctrl+S**, and run the tests again. Then press **Ctrl+Z** and **Ctrl+S**.

## 5. Give it away

1. Choose **Game > Publish...**
2. **win-x64**, which is Windows, and **linux-x64** are ticked. Set **Version** to `1.0.0`.
3. Take the tick off **Server**: this game is for one. Tick **Zip each folder**.
4. Click **Publish**.

![The Publish dialog](../../images/build-forest/yours-2-publish.jpg)

The first time takes a few minutes, since the editor fetches what the other system needs. Then your game is in the folder `dist` of the project; **Game > Open Publish Folder** takes you there:

```text
dist/
  Forest-1.0.0-win-x64/       Forest.Client.exe and what it needs
  Forest-1.0.0-win-x64.zip
  Forest-1.0.0-linux-x64/     Forest.Client and what it needs
  Forest-1.0.0-linux-x64.zip
```

5. Start `Forest.Client.exe` in the first folder. That is what your friends will see. They need nothing else: no .NET, and no editor. Send them the zip.

Windows may warn them about an unknown publisher. [Publish a build](../how-to/publish-a-build.md) says why, and what else there is to know.

## If it doesn't look right

| What you see | Why, and what to do |
|---|---|
| The editor says that the game doesn't build | The message names the file and the line. Compare it with the code above, save it, and press **Ctrl+R** |
| No second jump | Is the line with `DoubleJump` in `ForestPlugin.cs`? Then press **Ctrl+R** |
| The coward stands still | **From** is empty: drag **Player** onto it. And **PatrolChase** must be off, not deleted |
| It runs into a tree and stays there | It doesn't look for a way, it only runs. That's what **PatrolChase** and [navigation](../navigation.md) do better |
| The test expected `0` and got `1` | The gear can be taken too early. Look at **UsableWhen** on **Golden gear** |
| A test can't find **Player** | It reads the saved scene. Press **Ctrl+S**, and compare the names |
| **Add Tests** isn't there | You have tests already: the menu says **Run Tests** now |
| Publishing fails | **Output** says why. The first time, it needs the internet |

You can always compare with the finished chapter: open `samples/Forest/guide/chapter-7` ([how](index.md#if-you-get-lost)).

## You built a game

A valley, a camp, enemies, a quest, menus and saved games, and some hundred lines of code. What would make it yours? Some ideas, and where to read on:

| Idea | Read |
|---|---|
| Snow that falls, or rain | [Particles](../particles-and-trails.md) |
| Somebody who trades for bolts, or a second quest | [Dialogue](../dialogue.md) |
| A gate that needs a key, or a lift | [Things in the level](../gameplay.md#things-in-the-level) |
| Enemies that throw things | [Health and damage](../gameplay.md#health-and-damage) |
| Enemies with their own way of thinking | [AI](../ai.md) |
| Water, or a magic glow | [Custom shaders](../custom-shaders.md) |
| Grass that moves in the wind | [Foliage and wind](../foliage-and-wind.md) |
| Music that changes when a fight begins | [Audio](../audio.md) |
| The game in your language | [Localization](../localization.md) |
| A valley ten times as large | [Large scenes](../large-scenes.md) and [World streaming](../world-streaming.md) |
| Your own models and animations | [An animated model](../how-to/animated-model.md) |
| Playing with friends | [Multiplayer](../multiplayer.md) |
| Selling it on Steam | [Steam](../steam.md) |

Or start with an empty project, and build something else. You know how it goes now.
