# 2. The player

**You'll have:** a robot that walks, runs and jumps through the valley with animations that fit, a camera that follows it, and trees you can't walk through.

![The robot runs through the forest](../../images/build-forest/player-result.jpg)

**Time:** about 40 minutes. **Code:** none. **You need:** your project from [chapter 1](1-world.md), or a copy of `samples/Forest/guide/chapter-1`.

## 1. Make a player

1. Click **Terrain** in the Hierarchy, move the mouse over the view and press **F**.
2. Turn the wheel with the mouse on the crossing until the clearing fills the view. New objects appear in the middle of the window, so have the ground of the clearing there.
3. Choose **Create > Player** in the menu bar.
4. The editor says that a player needs two packages: **Gameplay**, with ready-made behaviours, and **3D physics**. Click **Add and Create**.

![The question whether to add the packages](../../images/build-forest/player-1-packages.jpg)

It adds them to your project, builds, and starts itself again with your scene as it was. That takes up to half a minute. Then a blue capsule stands on the ground: your player. The message in the toolbar says that the scene's camera follows it now.

![A small blue capsule on the crossing, selected](../../images/build-forest/player-2-player.jpg)

Try it:

5. Press **Play** and click into the view. **W**, **A**, **S**, **D** walk, **Space** jumps. Drag with the right button to look around, and turn the wheel to go nearer or farther.
6. Press **Stop**. The player is back where it was.

## 2. Run by default

In Forest you run, and hold Shift to walk quietly.

1. Click **Player** in the Hierarchy.
2. In the Inspector, find **CharacterMover3D** and set **Runs** to **NotHeld**: it runs while the run button is *not* held.

While you're there, look at **Run speed**, **Jump height** and the rest. Hover a name to read what it does. Change them during **Play** if you like: **Stop** puts them back.

## 3. The robot

The capsule is only a stand-in. Its look is two objects under the player, which you replace with the robot.

1. Click the small triangle before **Player** in the Hierarchy. Under it are **Body** and **Visor**.
2. Click **Body** and press **Delete**. Do the same with **Visor**.
3. Drag **robot** from the Assets panel onto **Player** in the Hierarchy. It becomes a child of the player, so it goes where the player goes.

The robot is twice as large as it should be:

4. With **robot** selected, find **Transform3D** in the Inspector. Closing **ModelRenderer** with its triangle brings it up.
5. Set all three numbers of **Scale** to `0.5`.

![The robot on the crossing; it is a child of Player in the Hierarchy](../../images/build-forest/player-3-robot.jpg)

Press **Play** and walk: the robot glides over the ground without moving its legs. That's next.

## 4. Idle, walk and run

The robot's file has animations in it. An **animation graph** decides which one plays when.

1. Click **robot** in the Hierarchy, *under* Player (not the file in Assets).
2. Choose **Window > Animation Graph**. The name `robot.animgraph.data.json` is filled in already.
3. Click **New**. The graph is made, and the robot uses it from now on.

The middle of the window is the canvas. Every animation is a **state**, a box on it, and arrows say how to get from one to the next.

Standing, walking and running are one state that blends between the three by speed:

4. Right-click an empty spot of the canvas, a little below **Entry**, and choose **Add Blend Tree State**. A box called **Blend** appears, with an arrow from **Entry**: the robot starts there.
5. On the right, change its **Name** to `Move` and press **Enter**.
6. Click **Edit tree**. The right side now shows the blend tree.
7. Type `speed` into **Parameter X** and press **Enter**. The player tells the graph its speed under that name.
8. Click **+ Child** three times, and set the three rows. The box on the left of a row is the animation (scroll down in its list for the last ones), the number is the speed it is for:

   | Animation | Speed |
   |---|---|
   | Robot_Idle | 0 |
   | Robot_Walking | 2 |
   | Robot_Running | 5 |

   These are the walk and run speeds of **CharacterMover3D**. In between, the graph mixes the two nearest.

![The blend tree with its three animations and their speeds](../../images/build-forest/player-4-blend.jpg)

## 5. Jump

1. Right-click an empty spot below **Move**, choose **Add State Playing**, and then **Robot_Jump**.
2. On the right, change its **Name** to `Jump` (press **Enter**), and take the tick off **Loop**.

Now the arrows. From moving to jumping:

3. Right-click the **Move** box, choose **Add Transition**, and click the **Jump** box.
4. On the right, click **+ Condition**. In the row that appears, replace the name with `jump` and press **Enter**; leave **True** beside it.
5. Set **Duration (s)** to `0.1`: a jump starts fast.

And back again, when it has landed:

6. Right-click the **Jump** box, choose **Add Transition**, and click the **Move** box.
7. Click **+ Condition**, and give it the name `grounded`, with **True**.
8. Tick **Exit time** and set the number beside it to `0.5`. The jump plays at least half way, so it isn't over before the robot has left the ground.

![The finished graph: Entry leads to Move, and two arrows connect Move and Jump](../../images/build-forest/player-5-graph.jpg)

9. Click **Save\*** at the top of the window. The graph is a file of its own, which **Ctrl+S** doesn't save.
10. Close the window with its **×**, and press **Ctrl+S** for the scene.
11. Press **Play**. The robot breathes when it stands, walks with Shift held, runs without, and jumps.

## 6. Trees you can't walk through

The trees are only a picture so far. Give them something to bump into.

1. Click **forest** in the Hierarchy.
2. Click **Add Component** in the Inspector, type `ScatterColliders` and click it in the list.
3. Click the folder button after its **Data** and choose **scatter/forest.scatter**, the same trees that are drawn.
4. Open **Prototypes (0)** right below it. It needs one shape for each model, in the same order: fir, then rock.
5. Click **+ Add**. For the fir, a post as thick as the trunk:

   | Field | Value |
   |---|---|
   | **Shape** | Capsule |
   | **Radius** | 0.35 |
   | **Height** | 7 |
   | **Offset** | 0, 3.5, 0 |

   ![The first shape: a capsule 7 meters high](../../images/build-forest/player-6-collider.jpg)

6. Click the **+ Add** below it. For the rock, set **Shape** to **Sphere** and **Radius** to `0.9`.

A few thousand shapes are only needed near the player. Mark it as the one that needs them:

7. Click **Player** in the Hierarchy. At the top of the Inspector, click the **+** after **Tags**, type `ScatterFocus` and click it.

## 7. Trees that step aside

When a tree is between the camera and the robot, you'd see nothing but branches. Let it fade.

1. Click **forest**. In the Inspector, close **ScatterColliders** with its triangle, and open **Prototypes (2)** under **ScatterRenderer**.
2. The first one, **[0]**, is the fir. Close its **LOD** and **Material** sections.
3. Tick **Fade as occluder**, and set **Occluder opacity** to `0`.

   ![The fir's settings with Fade as occluder ticked](../../images/build-forest/player-7-occluder.jpg)

4. Press **Ctrl+S**.

## 8. Run through your valley

1. Press **Play** and run into the forest. Trunks stop you, you slide along them, and trees in front of the camera vanish.
2. Run up your hill. Steep rock is too steep to climb: that's **Slope limit** on the player's **CharacterController3D**.
3. Press **Stop**. For the real thing, choose **Game > Build & Run**: the game opens in a window of its own.

A gamepad works too: left stick, right stick, and the bottom button jumps. **Window > Input** shows and changes the controls.

## If it doesn't look right

| What you see | Why, and what to do |
|---|---|
| The player falls through the world | It was put below the ground. Select it and set the second number of its **Position** to `15`; it drops the last bit |
| The keys do nothing in **Play** | Click into the view once. The keys go to whatever you clicked last |
| The robot stands beside the player, or doesn't move with it | It isn't under **Player**. Drag **robot** onto **Player** in the Hierarchy, and set its **Position** to `0, 0, 0` |
| It glides without moving its legs | Look for the name `speed` in **Parameter X**: small letters. Then check that **robot** has an **AnimationGraphPlayer** with the graph |
| It never jumps, but the player does | The condition on the arrow to **Jump** must be named `jump`, with **True** |
| It is stuck in the jump | The arrow back needs `grounded`, with **True** |
| It twitches on every jump | **Loop** is still ticked on **Jump**, or **Exit time** isn't set on the arrow back |
| Your graph is gone after a restart | It wasn't saved: **Save\*** in the Animation Graph window. The star means there are changes |
| You walk through trees | The **ScatterFocus** tag belongs on **Player**. And the shapes must be in the order fir, rock |
| It runs into nothing at all | The shapes are swapped, or **Offset** is `0`: then half of the post is under the ground |

You can always compare with the finished chapter: open `samples/Forest/guide/chapter-2` ([how](index.md#if-you-get-lost)).

## What's next

Chapter 3, the camp, is coming next: a hut, a campfire, sounds, and day and night.

Until then: try **View** on the camera's **FollowCamera** (**TopDown** suits Forest well), or read about [ready-made behaviours](../gameplay.md), [animation graphs](../animation.md#animation-graphs) and [scatter colliders](../large-scenes.md#scatter-sets).
