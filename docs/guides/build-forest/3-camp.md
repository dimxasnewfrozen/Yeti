# 3. The camp

**You'll have:** a hut you can walk into, a campfire with light, smoke and crackle, birds and wind, footsteps that sound like the ground you walk on, and days that turn into nights.

![The robot by the campfire in the evening, the hut behind it](../../images/build-forest/camp-result.jpg)

**Time:** about 50 minutes. **Code:** one short script, your first. **You need:** your project from [chapter 2](2-player.md), or a copy of `samples/Forest/guide/chapter-2`.

## 1. More art, and sounds

1. In the **Assets** panel, click **Import...** and go to `samples/Forest/guide/starter-assets/camp`.
2. Select all the files in it (**Ctrl+A**) and open them.

You get a campfire, a log, a floor for the hut, ten sounds and two files with data. Click a sound to hear it: **Play** is in the Inspector.

One of the data files, `robot.anim`, belongs to the robot. It says at which moment of an animation a foot touches the ground, and from when to when a punch can hit. The engine finds it by its name.

## 2. The hut

The hut is three models: a floor, walls and a roof. You put them under one empty object, so that they move as one.

1. Click **Player** in the Hierarchy, put the mouse over the view and press **F**. New objects appear there.
2. Choose **Create > Empty Entity**. At the top of the Inspector, click its name, **Entity**, and change it to `Hut`.
3. Under **Transform3D**, set **Position** to `-13`, `14`, `-7` and **Rotation** to `0`, `60`, `0`.
4. Drag **hut_floor** from Assets onto **Hut** in the Hierarchy. Do the same with **hut_walls** and **hut_roof**. They are now children of **Hut**.
5. Click **Hut** and press **F** with the mouse over the view.

![The hut on the grass, with its three parts in the Hierarchy](../../images/build-forest/camp-1-hut.jpg)

So far it is only a picture: you would walk through its walls.

6. With **Hut** selected, choose **Edit > Make Solid**. The message in the toolbar says that it made three objects solid. Each got a collider with the shape of its model.

### Look inside

When you go in, walls and roof hide you from the camera. Let them go away while you are inside. That takes two parts: what goes, and where you have to be.

1. Click the small triangle before **Hut**. Click **hut_walls**, hold **Ctrl** and click **hut_roof**. The Inspector shows both, and changes both.
2. Click **Add Component**, type `CameraOccluder` and click it in the list.
3. Set its **Group** to `1`, and **Blocking opacity** to `0`: they vanish when they are between you and the camera. (The **Collider3D** below has a **Group** too. Leave that one.)
4. Click **Hut**, and add the component `OccluderVolume`. This is the space inside.
5. Set its **Group** to `1`, **Size** to `4.7`, `2.8`, `4.7` and **Center** to `0`, `1.4`, `0`.

![The settings of CameraOccluder on the walls and the roof](../../images/build-forest/camp-2-occluder.jpg)

6. Press **Play** and walk to the hut: it is to the left of the crossing, with its door towards you. Inside, only the floor and the table are left, and still you can't walk through the walls.
7. Press **Stop**.

![Inside the hut: walls and roof are gone, the floor and the table are there](../../images/build-forest/camp-3-inside.jpg)

## 3. The campfire

1. Drag **campfire** from Assets into the view, anywhere on the ground. Set its **Position** to `9`, `14`, `2`.
2. Choose **Edit > Make Solid**, and press **F** with the mouse over the view.
3. Choose **Create > Effects > Fire**. Flames appear nearby, with smoke, sparks and a light that flickers.
4. Drag **Fire** onto **campfire** in the Hierarchy, and set its **Position** to `0`, `0`, `0`. Under another object, a position counts from that object.
5. Drag **log** from Assets into the view. Set its **Position** to `7.3`, `14`, `3.6` and its **Rotation** to `0`, `-47`, `0`. Choose **Edit > Make Solid**.
6. Press **Ctrl+D**. That makes a copy, **log (copy)**. Set its **Position** to `10.9`, `14`, `3.3` and its **Rotation** to `0`, `56`, `0`.

![The campfire burning between two logs](../../images/build-forest/camp-4-fire.jpg)

To see what the fire is made of, open **Fire** in the Hierarchy. The first three objects in it are **ParticleEmitter**s, each a stream of little pictures. **Light** has the component **LightFlicker**: set its **Amount** higher for a wilder fire.

## 4. Sounds

### The fire

1. Click **Fire** and add the component `AudioSource`.
2. Click the folder button after its **Sound** and choose **fire.wav**.
3. Tick **Loop**, so that it doesn't stop, and **Spatial**, so that it comes from the fire.
4. Set **Volume** to `0.6`, **Min distance** to `2` and **Max distance** to `18`: as loud as it gets from 2 meters, silent from 18.

### The forest

1. Choose **Create > Empty Entity**, name it `Forest sounds`, and set its **Position** to `0`, `14`, `0`.
2. Add the component `AmbienceZone`. It plays a sound everywhere in a box, and sprinkles others over it.
3. Set **Size** to `520`, `200`, `520`: the whole valley.
4. Choose **wind.wav** for **Loop**, and set **Volume** to `0.4`.
5. Under **Sprinkles**, set **Count** to `3`, and choose **bird-a.wav**, **bird-b.wav** and **bird-c.wav** for **Sound 0**, **Sound 1** and **Sound 2**. One of them sings every few seconds.

![The Ambience Zone with the wind and three birds](../../images/build-forest/camp-5-ambience.jpg)

### Footsteps

What a step sounds like depends on the ground. You give each kind of ground a number of your choice, and each number a sound:

| Ground | Number |
|---|---|
| Grass | 1 |
| Dirt | 2 |
| Rock | 3 |
| Snow | 4 |
| Wood | 5 |

1. Click **Terrain** in the Hierarchy and then the **Terrain** tab on the right. Click **0: ground_grass.png** in the list of layers and set its **Surface** to `1`.
2. Do the same for the others: **1: ground_dirt.png** gets `2`, **2: ground_rock.png** `3` and **3: ground_snow.png** `4`. Then press **Esc**, to put the paint brush away.
3. Go back to the **Inspector** tab. Click **hut_floor**, which is under **Hut**, and add the component `ColliderSurface`. Set its **Material** to `5`.
4. Click **Player** and add the component `Footsteps`. Choose **step-dirt.wav** for its **Sound**: that is for dirt, and for all ground without a sound of its own.
5. Click **Surfaces (0)** to open it, and click **+ Add** four times. Fill the four in:

   | | Surface | Sound |
   |---|---|---|
   | [0] | 1 | step-grass.wav |
   | [1] | 3 | step-rock.wav |
   | [2] | 4 | step-snow.wav |
   | [3] | 5 | step-wood.wav |

   ![Footsteps with a sound for each kind of ground](../../images/build-forest/camp-6-footsteps.jpg)

6. Press **Ctrl+S**, then **Play**, and listen: walk from the path onto the grass, to the fire, and into the hut. Press **Stop**.

## 5. Day and night

1. Choose **Create > Day and Night**. The new object has a **TimeOfDay**, which says what time it is, and a **DayClock**, which lets it pass.
2. Drag slowly over the number after **Hours**. The sun goes round, and sky, light and shadows go with it.
3. The nights are very dark. Click the folder button after **Profile** and choose **forest_day.data.json**. This is a file with the colours of the day, and its nights are blue and clear.
4. Set **Hours** to `17.5`, an hour before sunset.

![The clearing at 10, 17:30, 18:40 and 23 o'clock](../../images/build-forest/camp-7-hours.jpg)

**Day length** says how many minutes a whole day takes, `12` for now.

> [!TIP]
> To change the colours, click **forest_day** in Assets. Each value is a list of hours, and what it is at that hour. What you change shows at once, and **Ctrl+S** saves it.

## 6. Rest by the fire: your first script

Six minutes is a long night. Let the player skip it: whoever holds **E** by the fire sees the hours fly by. Nothing ready-made does that, so you write it. A **script** is a small C# class that you attach to an object, like a component.

1. Click **campfire** in the Hierarchy. At the bottom of the Inspector, click **Add Script**, then **Create script...**
2. Type the name `RestByTheFire` and click **Create**. The editor makes the file, builds your game and starts itself again. That takes a moment.
3. In the message **Script Ready**, click **Open It**. The file opens in your code editor. It is `Forest.Shared/Scripts/RestByTheFire.cs` in your project.
4. Replace everything in it with this, and save it:

   ```csharp
   using System.Numerics;
   using Yeti;
   using Yeti.Atmosphere;
   using Yeti.Input;
   using Yeti.Scripting;
   using Yeti.Transforms;

   namespace Forest;

   /// <summary>Lets the time fly while the player stands by the fire and holds the interact button.</summary>
   public sealed class RestByTheFire : Script
   {
       /// <summary>Who can rest here.</summary>
       public Entity Player;

       /// <summary>The object with the time of day.</summary>
       public Entity Clock;

       /// <summary>How near the player must be, in meters.</summary>
       public float Reach = 3f;

       /// <summary>How many hours go by each second.</summary>
       public float HoursPerSecond = 3f;

       /// <summary>Runs 60 times a second. Delta is the time in between.</summary>
       public override void OnFixedUpdate()
       {
           var distance = Vector3.Distance(Player.WorldPosition(), Entity.WorldPosition());
           var button = GetResource<InputActions>().Get("interact");
           if (distance > Reach || !button.IsDown) return;

           ref var time = ref Clock.Get<TimeOfDay>();
           time.Hours = (time.Hours + HoursPerSecond * Delta) % 24f;
       }
   }
   ```

5. Back in the editor, press **Ctrl+R**. That builds the game with your change. If it asks about unsaved changes, click **Save**.
6. Click **campfire** and scroll down in the Inspector to **RestByTheFire**. Its public fields are there, with your comments as their help.
7. Drag **Player** from the Hierarchy onto the field **Player**, and **Day and Night** onto the field **Clock**.

![The script in the Inspector, with Player and Day and Night filled in](../../images/build-forest/camp-8-script.jpg)

What it does, line by line:

- `Entity` is the object the script is on: the fire. `Player` and `Clock` are the ones you dragged in, so the script doesn't have to look for them.
- `Get("interact")` is an action from **Window > Input**: **E**, or the top button of a gamepad. The script doesn't care which.
- `Clock.Get<TimeOfDay>()` is the component you see in the Inspector. The `ref` before it means the component itself, not a copy: what you write into it counts.
- `Delta` is the time since the last call, a sixtieth of a second. Multiplied with it, "3 hours each second" is right at any speed. `% 24f` starts a new day after midnight.

## 7. An evening at the camp

1. Press **Ctrl+S**, then **Play**. Walk to the fire: it is to the right of the crossing.
2. Watch the sun go down, or hold **E** and see the night pass in a few seconds.
3. Press **Stop**. For the whole picture, choose **Game > Build & Run**.

## If it doesn't look right

| What you see | Why, and what to do |
|---|---|
| The parts of the hut are scattered | Each must be under **Hut**, with **Position** `0, 0, 0`. Drag it onto **Hut** in the Hierarchy |
| You walk through the walls | Click **Hut** and choose **Edit > Make Solid** |
| The roof stays when you go in | **Group** must be `1` in **CameraOccluder** on **hut_roof** and in **OccluderVolume** on **Hut** |
| The camera jumps to your back inside | The walls have no **CameraOccluder**: the camera stays in front of walls that can't vanish |
| The fire burns beside the stones | **Fire** isn't under **campfire**, or its **Position** isn't `0, 0, 0` |
| No light around the fire | It is there, but the sun is brighter. Set **Hours** to `21` |
| No sound at all | Sounds play during **Play** only. Look at **Volume** in the component: `0` is silent |
| Every step sounds the same | The numbers don't match. Compare **Surface** of the layers in the **Terrain** tab with the ones in **Footsteps** |
| No footsteps | **Footsteps** belongs on **Player**, not on **robot** |
| The sun doesn't move | **DayClock** must be **Enabled**. And time only passes during **Play** |
| The editor says that the game doesn't build | The message names the line. Compare it with the code above. After you saved the file, press **Ctrl+R** again |
| **E** does nothing | Stand closer, within 3 meters of the fire. And look whether **Player** and **Clock** are filled in |

You can always compare with the finished chapter: open `samples/Forest/guide/chapter-3` ([how](index.md#if-you-get-lost)).

## What's next

It's peaceful here. [Chapter 4: Enemies](4-enemies.md) changes that.

To know more about what you used: [Fading what hides the player](../cameras.md#occluders-fade-and-cutaway), [Particles](../particles-and-trails.md), [Audio](../audio.md), [Time of day](../sky-and-atmosphere.md#time-of-day) and [Scripts](../scripts-and-data-assets.md).
