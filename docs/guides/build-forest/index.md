# Build Forest, step by step

You'll build the Forest sample in YetiEditor, starting from an empty project: a valley ringed by mountains, a robot you run around as, a camp, enemies in the woods, a small quest, and menus around it. Each chapter ends with something you can play.

![A robot standing in a pine forest with mountains behind it](../../images/build-forest/player-result.jpg)

Most of it is done in the editor. Where a short script is the better tool, the chapter gives you all of it and explains it.

## The chapters

| | Chapter | What you'll have | Time |
|---|---|---|---|
| 1 | [The world](1-world.md) | A valley with hills, mountains, paths, trees and rocks, under a sky with sun, shadows and a little fog | about 45 minutes |
| 2 | [The player](2-player.md) | A robot that walks, runs and jumps through the valley, animated, with a camera behind it | about 40 minutes |
| 3 | [The camp](3-camp.md) | A hut, a campfire, sounds, day and night, and your first script | about 50 minutes |
| 4 | [Enemies](4-enemies.md) | Robots that patrol, chase and fight, and health | about 50 minutes |
| 5 | [The quest](5-quest.md) | R-7, a conversation with choices, the golden gear and a reward | about 60 minutes |
| 6 | [Menus and saving](6-menus.md) | Health and items on the screen, a main menu, a pause menu, settings, saved games | about 30 minutes |
| 7 | [Make it yours, and share it](7-yours.md) | Your own rules in C#, a test, and a build to give away | about 45 minutes |

## What you need

- **YetiEditor**, running. [Getting started](../getting-started.md) takes you there in ten minutes, and has a tour of the panels.
- **The Yeti repository** on your computer, which you have if you started the editor from it. The art and the finished chapters are in it.
- A mouse with a wheel. You'll move around a large level a lot.

You don't need to know the editor. Chapters 1, 2 and 6 have no code at all; 3, 4 and 5 have one short script each, and 7 is about code.

## The art

Everything you import is in one folder of the repository:

```
samples/Forest/guide/starter-assets
```

It holds a fir, a rock, the two parts of a hut, a robot, four ground textures and a height map. Four folders in it, `camp`, `enemies`, `quest` and `menus`, have what chapters 3 to 6 add. All of it is free to use for anything (CC0, and the font under the Open Font License); `LICENSE.txt` in the folder says where each file comes from.

## If you get lost

The finished state of each chapter is a project you can open:

| Chapter | Project |
|---|---|
| 1 | `samples/Forest/guide/chapter-1` |
| 2 | `samples/Forest/guide/chapter-2` |
| 3 | `samples/Forest/guide/chapter-3` |
| 4 | `samples/Forest/guide/chapter-4` |
| 5 | `samples/Forest/guide/chapter-5` |
| 6 | `samples/Forest/guide/chapter-6` |
| 7 | `samples/Forest/guide/chapter-7` |

In the editor choose **File > Open Project...**, type the folder's path under **Open project** and click **Open**. The first time, the editor asks whether you trust it. Look at a value there, or copy the folder somewhere and start the next chapter from it.

> [!NOTE]
> A copy outside the repository has to know where the engine is: in the copy's `Directory.Build.props`, set `YetiSource` to the full path of the repository's `src` folder.

## How the steps are written

- **Bold** is something you see on screen: a menu, a button, a field.
- **File > Save Scene** means: open the File menu, choose Save Scene.
- To set a number, **double-click it**, type, and press **Enter**.
- **Ctrl+Z** takes back anything, a brush stroke too.
- A field with a small box before its value is off until you tick the box.

Ready? [Chapter 1: The world](1-world.md).
