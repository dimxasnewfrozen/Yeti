# 4. Enemies

**You'll have:** red robots that patrol the woods, see and hear you, chase you and hit you; a punch that hurts them back; health, and a camp to come back to when you lose.

![The robot and a red robot fighting on the path](../../images/build-forest/enemies-result.jpg)

**Time:** about 50 minutes. **Code:** one script of a few lines. **You need:** your project from [chapter 3](3-camp.md), or a copy of `samples/Forest/guide/chapter-3`.

## 1. An enemy with a route

1. In the **Assets** panel, click **Import...**, go to `samples/Forest/guide/starter-assets/enemies`, and open the two sounds in it: **hit** and **swing**.
2. Click **Player** in the Hierarchy, put the mouse over the view and press **F**.
3. Choose **Create > Enemy with a Patrol Route**. An enemy needs two more packages, **AI** to decide and **Navigation** to find its way. Click **Add and Create**.

The editor adds them, builds and starts again. Then there are two new objects: **Enemy**, a red capsule with a visor, and **Route**, four points with blue lines between them. The enemy walks from point to point.

Move them out of the camp, to the path that leads north-east:

4. Click **Enemy** in the Hierarchy, hold **Ctrl** and click **Route**. Set **Position** to `24`, `40`, `-22`. That is high in the air; you'll get them down in a moment.
5. Press **End**. That is **Edit > Drop to Ground**: each of them now stands on what was under it.
6. Click **Route** alone and set its **Scale** to `3`, `1`, `3`. The route is three times as wide now.
7. Open **Route** with its triangle. Click **Point 1**, hold **Shift** and click **Point 4**, and press **End**. Now the points are on the ground, too.
8. Click **Enemy** and press **F** with the mouse over the view.

![The enemy on the path, with its route around it](../../images/build-forest/enemies-1-route.jpg)

The yellow lines show what it sees: 15 meters ahead, but not through trees. The blue circle is how far it hears. It hears you run, but not walk: that's what **Shift** is for. Both are in its **Perception** component.

9. Press **Play** and go and meet it. It comes after you, and hits. Run away far enough, or hide behind trees, and it looks for you, gives up and goes back to its route. Press **Stop**.

The enemy finds its way around trees, rocks and the hut. For that, the editor makes a map of where one can walk when you press **Play**, from everything that is solid.

## 2. Make it a robot

As in [chapter 2](2-player.md#3-the-robot), the capsule is only a stand-in:

1. Open **Enemy** with its triangle. Click **Body** and press **Delete**, then do the same with **Visor**.
2. Drag **robot** from Assets onto **Enemy** in the Hierarchy, and set its **Scale** to `0.5`, `0.5`, `0.5`.
3. Click **Add Component**, type `AnimationGraphPlayer` and click it. For its **Graph**, choose **robot.animgraph.data.json**: enemies move like you.
4. Under **ModelRenderer**, click the white bar after **Tint**. In the last field, type `#FF6A5AFF` and press **Enter**. Now you can tell them from yourself.

![The red robot on the path](../../images/build-forest/enemies-2-robot.jpg)

## 3. Punch and fall

The attacks have no animation yet, nor has losing. Both go into the graph, for you and the enemies at once.

1. Click **robot** under **Enemy** and choose **Window > Animation Graph**.
2. Hold the middle mouse button and drag the canvas to the left, to get some room on the right.

The punch:

3. Right-click the empty space to the right of **Move**, choose **Add State Playing**, and then **Robot_Punch**. On the right, change its **Name** to `Punch` (press **Enter**) and take the tick off **Loop**.
4. Right-click **Move**, choose **Add Transition**, and click **Punch**. Click **+ Condition**, replace the name with `attack` and press **Enter**. Set **Duration (s)** to `0.1`.
5. Right-click **Punch**, choose **Add Transition**, and click **Move**. Tick **Exit time** and leave the `1`: it goes back when the punch is over.

And falling down, which can happen at any time:

6. Right-click the empty space below **Punch**, choose **Add State Playing**, and then **Robot_Death**. Change its **Name** to `Dead`, and take the tick off **Loop**.
7. Right-click **Any State**, choose **Add Transition**, and click **Dead**. Click **+ Condition** and name it `dead`, with **True**.
8. Right-click **Dead**, choose **Add Transition**, and click **Move**. Click **+ Condition** and name it `dead`, too, but choose **False** after it. That's for getting up again.

![The graph with Punch and Dead beside Move and Jump](../../images/build-forest/enemies-3-graph.jpg)

9. Close the window and press **Ctrl+S**.

## 4. Hits you can feel

First the timing. The punch should hurt when the fist is out, not when you press the button.

1. Click **Player**, hold **Ctrl** and click **Enemy**. What you change now changes for both.
2. Find **MeleeAttack**. Set **Timing** to **AnimationEvents** and **Duration** to `0.8`, about as long as the animation.

The file `robot.anim` from the last chapter has the events: click it in Assets and open **Events** to see them. The punch turns its hitbox on 30% into the animation, and off at 60%.

Then what one sees and hears:

3. Click **Player** alone. Add the component `CombatEffects`, and then the component `HealthBar`. The enemy has both already.
4. Click **Player**, hold **Ctrl** and click **Enemy** again. In **CombatEffects**, choose **swing.wav** for **Attack sound** and **hit.wav** for **Hurt sound**.
5. Click **Player** alone. In **MeleeAttack**, set **Hit stop** to `0.07`. The game stands still for that long when you hit. You don't see it, but you feel it.

![Combat Effects with its two sounds](../../images/build-forest/enemies-4-effects.jpg)

6. Press **Play** and fight. The left mouse button punches, in the direction you walk or face. Whoever is hit lights up, sparks fly, and the damage rises as a number. The bar over a head shows how much health is left. Three hits, and the robot falls. Press **Stop**.

What each of them can take and deal out is in **Health** and in **Damage** of **MeleeAttack**. The enemy has 60 and takes 10 from you with each hit; you have 100 and take 20.

## 5. Back to the camp

When you lose, you come back after two seconds, but where the level started. Come back at the fire instead:

1. Click **campfire** and press **F** with the mouse over the view.
2. Choose **Create > Checkpoint**. Set its **Position** to `6.5`, `14`, `1`.
3. Take the tick off **Checkpoint**. With it, only those who have been there come back there. Without it, everybody does.
4. Open **Checkpoint** with its triangle, click **Body** and press **Delete**. The green disc isn't needed: the fire is easy to find.

## 6. A fire that heals

Lost half your health? Back to the fire. This is your second script, and it's shorter than the first.

1. Click **campfire**, then **Add Script** and **Create script...** Name it `HealByTheFire` and click **Create**.
2. Click **Open It** when it's ready, replace everything in the file with this, and save it:

   ```csharp
   using System.Numerics;
   using Yeti;
   using Yeti.Gameplay;
   using Yeti.Scripting;
   using Yeti.Transforms;

   namespace Forest;

   /// <summary>Gives the player health back while they are by the fire.</summary>
   public sealed class HealByTheFire : Script
   {
       /// <summary>Who is healed here.</summary>
       public Entity Player;

       /// <summary>How near the player must be, in meters.</summary>
       public float Reach = 4f;

       /// <summary>How much health comes back each second.</summary>
       public float HealthPerSecond = 10f;

       /// <summary>Runs 60 times a second.</summary>
       public override void OnFixedUpdate()
       {
           if (Vector3.Distance(Player.WorldPosition(), Entity.WorldPosition()) > Reach) return;

           ref var health = ref Player.Get<Health>();
           if (!health.IsDead) health.Current = MathF.Min(health.Max, health.Current + HealthPerSecond * Delta);
       }
   }
   ```

3. Press **Ctrl+R** in the editor. Then click **campfire** and drag **Player** onto the field **Player** of **HealByTheFire**, as you did with the other script.

`Health` is the same component that you see on **Player** in the Inspector. All the ready-made behaviours are like this: plain values, which your scripts can read and change.

## 7. More of them

One enemy knows all it needs, so make copies.

1. Click **Enemy**, hold **Ctrl** and click **Route**. Press **Ctrl+D**. The copy of the enemy walks the copy of the route.
2. The copies are selected. Set **Position** to `-24`, `40`, `-46` and press **End**. This one guards the path to the north.
3. Open **Route (copy)**, select its four points as before, and press **End**.
4. Do the same once more: click **Enemy** and **Route**, press **Ctrl+D**, set **Position** to `46`, `40`, `-56`, press **End**, and drop the points. That is the end of the north-east path, where the quest will be.
5. Press **Ctrl+S**.

## 8. Win or lose

1. Press **Play**, or choose **Game > Build & Run**.
2. Sneak up on the first one with **Shift** held, or let it come. Two at once hit twice as often, so fight them one by one, and heal at the fire in between.
3. Lose once, on purpose: stand still until you fall. You wake up at the camp.

Too easy? Give the enemies more **Health**, a faster **Run speed**, or a shorter **Attack every** in **PatrolChase**. Select all of them first, and change them at once.

## If it doesn't look right

| What you see | Why, and what to do |
|---|---|
| The enemy stands still | Its **PatrolChase** has no **Route**: drag **Route** onto the field. Right after **Play** it waits a moment for its map |
| It walks on the spot or into a tree | A point of its route is inside a tree or a rock. Move that point a little |
| A route hangs in the air | Select its points and press **End** |
| It doesn't notice you | It looks the other way and you're walking. Or both have the same number in **Team**: you are 1, enemies are 2 |
| It glides without moving its legs | **robot** under **Enemy** needs an **AnimationGraphPlayer** with the graph |
| Nobody punches, but hits count | The condition on the arrow to **Punch** must be named `attack`, in small letters |
| Punches never hit | With **Timing** on **AnimationEvents**, the file `robot.anim.data.json` must be in Assets, beside **robot**. It came with the art of chapter 3 |
| Somebody punches again and again | **Loop** is still ticked on **Punch** |
| The robot falls over and over, or stands up again | **Loop** is still ticked on **Dead**, or the arrow back has `dead` with **True** instead of **False** |
| No numbers and no bar | **CombatEffects** and **HealthBar** belong on **Player** and **Enemy**, not on the robots under them |
| You come back at the crossing | **Checkpoint** is still ticked on the checkpoint, and you haven't touched it |

You can always compare with the finished chapter: open `samples/Forest/guide/chapter-4` ([how](index.md#if-you-get-lost)).

## What's next

[Chapter 5: The quest](5-quest.md) gives you a reason to go out there: R-7, a conversation, and the golden gear at the end of the north-east path.

Something to try before: put a **ProjectileAttack** on an enemy in place of its **MeleeAttack** and set its **Attack distance** to `12`, or read about [enemies](../gameplay.md#enemies), [health and damage](../gameplay.md#health-and-damage) and [navigation](../navigation.md).
