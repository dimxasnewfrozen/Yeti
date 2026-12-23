# 1. The world

**You'll have:** a valley 512 meters wide, with a clearing in the middle, dirt paths, some 2,800 trees and rocks, mountains with snow around it, and a sky with a sun that casts shadows.

![A clearing where dirt paths cross, pine forest behind it, and mountains with snow on the horizon](../../images/build-forest/world-result.jpg)

**Time:** about 45 minutes. **Code:** none. **You need:** [YetiEditor and the starter assets](index.md#what-you-need).

## 1. A new project

1. Start YetiEditor. It opens on the project hub.
2. Under **New project**, set **Name** to `Forest`.
3. Set **Location** to a folder for your projects, such as `C:\YetiProjects`.
4. Choose the **3D** template, and leave **Engine** on **Local engine source**.
5. Click **Create**.

![The hub's New project form filled in for Forest](../../images/build-forest/world-1-hub.jpg)

The first build takes up to a minute. Then you see a blue cube on a green floor. On the left is the **Hierarchy**, the list of what is in the scene; on the right the **Inspector**, with the values of what you select; at the bottom **Assets**, your project's files.

You don't need the cube and the floor:

6. Click **Cube** in the Hierarchy and press **Delete**. Do the same with **Ground**.

## 2. The art

1. In the **Assets** panel, click **Import...**. Your system's file dialog opens.
2. Go to `samples/Forest/guide/starter-assets` in the Yeti repository.
3. Select all the files in it (**Ctrl+A**) and open them.

The files are now tiles in Assets: `fir`, `rock`, `robot`, four `ground_` textures and more. They were copied into your project, so you can change them freely.

## 3. The valley

The ground is a **terrain**: a grid of heights that you shape and paint.

1. Choose **Terrain > Create Terrain...** in the menu bar. The **Terrain** panel comes to the front, on the right.
2. Set these values:

   | Field | Value |
   |---|---|
   | **Size (m)** | 512 |
   | **Resolution** | 513 |
   | **Chunk size** | 64 |
   | **Height range (m)** | 110 |
   | **Name** | `valley` |

   ![The Create Terrain form with the values above](../../images/build-forest/world-2-create.jpg)

3. Click the **Create** button under them.

You see a large flat square from above. Shaping mountains with a brush takes a while to learn, so this valley starts from a **height map**: a grey picture where brighter means higher.

4. At the bottom of the Terrain panel, click **Heightmap** to open that section.
5. Click the folder button at the end of the **Image** field and choose **valley_height.png**.
6. Click **Import**.

![The valley without colours: a flat floor surrounded by mountains](../../images/build-forest/world-3-heightmap.jpg)

### Moving around

Try this now. You'll need it in every chapter.

| Do this in the view | To |
|---|---|
| Turn the wheel | Move towards what is under the cursor, or away from it |
| Drag with the right button | Look around |
| Drag with the middle button | Slide sideways |
| Click **Terrain** in the Hierarchy, put the mouse over the view, press **F** | See the whole valley again |

## 4. Grass, rock and snow

A terrain has up to eight **layers**, each with a texture. You'll make four.

1. Close the **Heightmap** section again: click its title.
2. Under **Layers**, click **+ Add layer**. Click the folder button after **Texture** and choose **ground_grass.png**. The whole valley turns green.
3. Click **+ Add layer** and choose **ground_dirt.png** for its **Texture**.
4. Click **+ Add layer** and choose **ground_rock.png**. Set its **Tiling (m)** to `20`, so that the pattern is large, and tick **Triplanar**, so that it doesn't stretch on cliffs.
5. Click **+ Add layer** and choose **ground_snow.png**.

Only the first layer shows, because nothing is painted with the others yet. Snow first: it lies above 58 meters.

6. Click **3: ground_snow.png** in the list. That picks the layer and the paint brush, and the **Brush** section above shows its limits.
7. Set **Min height (m)** to `58`.
8. Click **Paint Everywhere**. The mountains turn white.

Then rock, wherever it is steep:

9. Click **2: ground_rock.png**.
10. Set **Min height (m)** back to `0`, and **Min slope (degrees)** to `38`.
11. Click **Paint Everywhere**.
12. Set **Min slope (degrees)** back to `0`, for the paths you'll paint later.

![Green valley floor, brown cliffs, snow on the mountains](../../images/build-forest/world-4-painted.jpg)

## 5. A hill of your own

Now use a brush. You'll raise one hill beside the clearing, which is in the middle of the valley.

1. Click **Terrain** in the Hierarchy, move the mouse over the view and press **F**.
2. In the Terrain panel, set **Tool** to **Raise** and **Size (radius m)** to `40`. A yellow ring on the ground shows where the brush is.
3. Put the ring on the grass, to the right of the middle. The line **Under the brush** in the panel tells you where that is: go to about **x 80, z 0**.
4. Hold the left mouse button for about four seconds without moving. The ground rises.
5. Set **Tool** to **Smooth**, and drag over the hill for a second or two until it looks natural.

![A round hill on the valley floor, with the brush's ring around it](../../images/build-forest/world-5-hill.jpg)

If you don't like it, press **Ctrl+Z** and try again. Every stroke is one step.

> [!TIP]
> Do your sculpting before you plant trees. Trees stay at the height where they were put when the ground under them moves.

## 6. Paths

Four paths meet in the clearing. They are paint: the dirt layer.

1. Click **1: ground_dirt.png** in the list of layers.
2. Press **F** with the mouse over the view, then drag down with the right button until you look straight down.
3. Set **Strength** to `1` and **Size (radius m)** to `8`.
4. Move the mouse until **Under the brush** says about **x 0, z 0**. Turn the wheel away from you about four steps there, to get closer, and click once. That is the middle of the clearing.
5. Set **Size (radius m)** to `2.5`.
6. Paint four paths, starting from that spot each time. Drag slowly, or in several strokes:

   | Path | Goes to | On the way |
   |---|---|---|
   | North-east | x 46, z −58 | x 24, z −22 |
   | North | x −36, z −100 | x −14, z −30 |
   | West | x −140, z 64 | x −40, z 30 |
   | South | x 36, z 70 | x 16, z 20 |

![The four paths from above, meeting in a round patch of dirt](../../images/build-forest/world-6-paths.jpg)

They don't have to match the picture. The one to the north-east will lead to the quest, so keep that one.

7. Press **Esc** to put the brush away.
8. Press **Ctrl+S**. Saving the scene saves the terrain too.

## 7. Trees and rocks

Trees aren't placed one by one. A **scatter set** holds thousands of them, and you give it rules.

1. Choose **Window > Scatter**. A **Scatter** panel opens on the right.
2. Change **File** to `scatter/forest.scatter` and click **Create Scatter Set**. A **forest** object appears in the Hierarchy.
3. Click **Add Model...** and choose **fir.glb**. Click it again and choose **rock.glb**.

The trees come first:

4. Under **Models**, take the tick off **rock**, so that only **fir** is ticked.
5. Under **Brush**, set these rules. The others stay as they are.

   | Field | Value | What it means |
   |---|---|---|
   | **Density** | 0.016 | Trees per square meter: one for every 60 |
   | **Spacing** | 3.4 | Never closer together than this |
   | **Scale min**, **Scale max** | 0.7, 1.4 | Small and tall ones |
   | **Slope max** | 32 | None on cliffs |
   | **Height max** | 52 | None in the snow |
   | **Offset** | −0.25 | A little into the ground, so that no trunk floats on a slope |
   | **Keep off layer** | 1: ground_dirt | None on the paths |

   ![The Scatter panel with the rules for the firs](../../images/build-forest/world-7-scatter.jpg)

6. Click **Fill the Terrain**. About 1,900 trees appear.

Then the rocks:

7. Take the tick off **fir** and tick **rock**.
8. Change the rules: **Density** `0.004`, **Spacing** `2.5`, **Scale min** `0.5`, **Scale max** `1.8`, **Align to normal** `1` (they lean with the ground), **Slope max** `55`, **Height max** `110`, **Offset** `-0.3`.
9. Click **Fill the Terrain**. The top of the panel now says about 2,800 placed.

Last, clear the middle for the camp:

10. Tick **fir** again, so that both are ticked.
11. Set **Tool** to **Erase** and **Radius** to `26`.
12. Put the red ring on the spot where the paths meet, and click once.

![The red ring of the eraser around the crossing, seen from above](../../images/build-forest/world-8-clearing.jpg)

13. Press **Esc**, then **Ctrl+S**.

## 8. Sky and sun

1. Click **Camera** in the Hierarchy. In the **Inspector**, click **Add Component**, type `Sky`, and click **Sky** in the list. A sky appears behind the mountains.
2. Click **Sun** in the Hierarchy. Under **DirectionalLight**, tick **Cast shadows**.
3. Under **Transform3D**, set **Rotation** to `-40`, `-46`, `0`. The first number is how high the sun stands, the second where it shines from.

## 9. Light, fog and shadows

How a scene looks as a whole is in the **Lighting** panel, and is saved with the scene.

1. Choose **Window > Lighting** and click **Create Scene Look**.
2. Tick the box of each of these fields, then set its value:

   | Field | Value | What it does |
   |---|---|---|
   | **Ambient intensity** | 0.45 | The light in the shadows |
   | **Fog start** | 150 | Clear air up to here... |
   | **Fog end** | 2000 | ...and nothing but fog here. The mountains get a little of it |
   | **Shadow distance** | 90 | Shadows this far from the camera |
   | **Shadow cascades** (under **Look**) | 4 | Sharp near you, and all the way out |

   ![The Lighting panel with the five fields set](../../images/build-forest/world-9-lighting.jpg)

3. Click the titles **Light and fog** and **Look** to close those sections. Open **Post-processing** and click **Add Post-processing**.
4. Each effect is a section of its own. The ones marked **off** are closed: click one to open it.

   | Effect | Set |
   |---|---|
   | **Tone mapping** | **Mode** AgX |
   | **Bloom** | Tick **Enabled**. **Intensity** 0.3 |
   | **Ambient occlusion** | Tick **Enabled**. **Radius** 0.7 |
   | **Color grading** | Tick **Enabled**. **Contrast** 1.05, **Saturation** 1.15, **Vignette** 0.2 |

   ![The Post-processing section with Color grading open](../../images/build-forest/world-10-post.jpg)

5. Press **Ctrl+S**.

## 10. Look at it

The view you work in isn't the game's camera. Put that one in the clearing:

1. Click **Camera** in the Hierarchy. In the Inspector, find **Transform3D**; it helps to close **Camera3D** and **Sky** with the small triangles before their names.
2. Set **Position** to `-16`, `18`, `17` and **Rotation** to `-5`, `-45`, `0`.
3. Press **Play** in the toolbar. You look across the crossing to the mountains, as in the picture at the top.
4. Press **Stop**, then **Ctrl+S**.

Any other place will do as well: move the view until you like what you see, select **Camera**, and choose **Edit > Align With View**.

To see it in a window of its own, choose **Game > Build & Run**.

## If it doesn't look right

| What you see | Why, and what to do |
|---|---|
| Painting does nothing | **Min slope** or **Min height** still has a value from an earlier step: set both to `0`. Or **Tool** isn't **Paint**: click the layer again |
| Clicking in the view paints instead of selecting | A brush is still active. Press **Esc** |
| The whole valley turned to rock or snow | **Paint Everywhere** ran without its limit. Press **Ctrl+Z**, set the limit, click again |
| No ring under the mouse | The brushes work on the selected object. Click **Terrain** (or **forest**, for trees) in the Hierarchy |
| **Fill the Terrain** is grey | No model is ticked under **Models** |
| Trees on the paths | **Keep off layer** was **None**. Press **Ctrl+Z**, choose the dirt layer, and fill again |
| Trees hang in the air, or are buried | The ground was changed after they were planted. Tick both models, erase around the spot, then set **Tool** to **Paint** and paint there with the firs' rules |
| No shadows | **Cast shadows** on the **Sun**, and **Shadow distance** in **Lighting** |
| **Play** shows only sky or ground | The camera is somewhere else. Set its **Position** and **Rotation** as in step 10 |
| Everything is one flat colour | The camera is under the ground: the clearing is at height 14 |

You can always compare with the finished chapter: open `samples/Forest/guide/chapter-1` ([how](index.md#if-you-get-lost)).

## What's next

[Chapter 2: The player](2-player.md) puts a robot into the valley and lets you run around in it.

To know more about what you used: [Terrain](../terrain.md), [Scatter sets](../large-scenes.md#scatter-sets), [Sky and atmosphere](../sky-and-atmosphere.md), [A scene's look](../rendering-and-shadows.md#a-scenes-look) and [Post-processing](../post-processing.md).
