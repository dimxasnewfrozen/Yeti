# 6. Menus and saving

**You'll have:** a health bar and the things you carry on the screen, a main menu, a pause menu, settings for graphics, sound and keys, and saved games: close it tonight, and go on tomorrow where you were.

![The main menu in front of the forest](../../images/build-forest/menus-result.jpg)

**Time:** about 30 minutes. **Code:** none. **You need:** your project from [chapter 5](5-quest.md), or a copy of `samples/Forest/guide/chapter-5`.

## 1. Health on the screen

What lies on the screen is made of **UI** objects. They are in the Hierarchy like everything else, but their place is on the screen and not in the valley.

1. In the **Assets** panel, click **Import...**, go to `samples/Forest/guide/starter-assets/menus`, and open the two pictures in it.
2. Click **HUD** in the Hierarchy and choose **Create > UI > Health Bar**. It appears in the lower left corner, under **HUD**.
3. With **Health Bar** selected, choose **Create > UI > Text**. New UI goes onto what is selected, so the text is on the bar.
4. Under **UiText**, set **Text** to `Health` and **Size** to `16`.

![The health bar with its text, selected in the view](../../images/build-forest/menus-1-health.jpg)

The bar follows the player's **Health** by itself, and turns red when little is left.

### Moving things about

Try this with the health bar. You'll need it for any screen of your own. **Ctrl+Z** takes it back.

| Do this | To |
|---|---|
| Drag it in the view | Move it |
| Drag one of the blue squares | Make it larger or smaller |
| Click **Anchor presets...** under **UiRect**, hold **Alt** and click a picture | Put it into that corner or edge of the screen |
| Click the bar after **Color** under **UiPanel** | Give it another colour |

The anchor is what an object holds on to. Something anchored to the right stays at the right, however wide the player's screen is.

## 2. What you carry

1. Click **HUD** and choose **Create > UI > Items**. Four slots appear in the lower right corner.
2. In the Inspector, click **Items (0)** to open it, and click **+ Add** twice. Fill them in:

   | | Item | Icon | Tooltip |
   |---|---|---|---|
   | [0] | `golden gear` | icon_gear.png | `R-7's golden gear` |
   | [1] | `gold bolt` | icon_bolt.png | `Gold bolts: punches hurt twice as much` |

   ![The two items with their pictures](../../images/build-forest/menus-2-items.jpg)

3. Press **Ctrl+S**.

During **Play** the slots show only when there is something in them.

## 3. A main menu

1. Choose **Create > UI > Main Menu**. It needs the package **Menus**. Click **Add and Create**.

After the restart there is a menu in front of your valley, with the name of your game and four buttons that work already.

![The main menu in the editor](../../images/build-forest/menus-3-main.jpg)

2. Open **Main Menu** in the Hierarchy, then **Side** and **Buttons** in it. Click **New Game**. Its component **MenuButton** says what it does: **StartGame**. Look at the others, too.
3. Click **Player** in the Hierarchy. The menu is gone. It only shows while you work on it, so that it isn't in the way.

> [!TIP]
> To change the title, click **Title** under **Side** and set its **Text**.

## 4. Pause and settings

1. Choose **Create > UI > Pause Menu**. It opens with **Escape**, or **Start** on a gamepad.
2. Choose **Create > UI > Settings**. The **Settings** buttons of both menus open it.
3. Press **Ctrl+S**.

![The settings in the editor](../../images/build-forest/menus-4-settings.jpg)

Each of the three has a **MenuScreen**, with two fields that decide the rest:

| Object | Opens | Stops time |
|---|---|---|
| **Main Menu** | **AtStart**: when the game starts | No: the fire goes on burning behind it |
| **Pause Menu** | **OnPause**: with **Escape** | Yes |
| **Settings** | **WhenAsked**: a button opens it, and **Back** leads to where you came from | Yes, when you came from the pause menu |

While any of them is open, the player stands still and the HUD hides.

## 5. Save, close, continue

1. Press **Play**. The main menu opens. **Continue** is dark: there is nothing to continue yet.
2. Click **New Game**. Talk to R-7, and fight somebody.
3. Press **Escape** and click **Save**. The button says **Saved** for a moment.
4. Click **Quit to Menu**, and then **Quit**. In the editor that stops **Play**.
5. Press **Play** again and click **Continue**. You are where you were.

![The pause menu after saving](../../images/build-forest/menus-5-pause.jpg)

A saved game remembers where everybody is and how much health they have, who was defeated, what you carry, what you have taken, the hour, your last checkpoint, and the variables of the conversations, so the quest too. You didn't have to say any of that: it's what the ready-made behaviours keep.

And the script from the last chapter? It looks at `quest` all the time instead of waiting for the moment it changes. So the bolts still work after **Continue**.

## 6. The real thing

1. Choose **Game > Build & Run**. The game opens in a window of its own.
2. Click **Settings**. Change the window, the quality and the volume, and click a key to choose another. **Apply** keeps it all, also for the next time; **Back** without it takes it back.

![The settings in the game, with the keys on the right](../../images/build-forest/menus-6-game.jpg)

In the editor, the graphics part does nothing: that window isn't the game's.

3. Save, click **Quit to Menu** and **Quit**, start it again and continue.

The save is a text file, `saves/game.json`, in `%APPDATA%\Forest` on Windows and `~/.config/Forest` on Linux. You can read it. Delete it to start afresh.

## If it doesn't look right

| What you see | Why, and what to do |
|---|---|
| The health bar isn't in the corner | Click **Health Bar**, click **Anchor presets...**, hold **Alt** and click the picture in the third row, first column |
| New UI is on top of something else | It went onto what was selected. Drag it onto **HUD** in the Hierarchy |
| Slots without pictures | **Item** must be written as in **Pickup** and in the conversation |
| No main menu during **Play** | **Opens** of its **MenuScreen** must be **AtStart** |
| The menu covers the view while you edit | It, or something in it, is selected. Click another object |
| A **Settings** button does nothing | Click it in the Hierarchy and drag **Settings** onto the field **Screen** of its **MenuButton** |
| **New Game** or **Continue** brings back an old level | The game loads the saved scene. Press **Ctrl+S** before **Play** |
| **Save** is dark | Nobody can save while they are down. Wait until you are back at the camp |

You can always compare with the finished chapter: open `samples/Forest/guide/chapter-6` ([how](index.md#if-you-get-lost)).

## What's next

[Chapter 7: Make it yours, and share it](7-yours.md) is the last one: your own rules in code, a test, and a build to give away.

To know more about what you used: [Menus and saved games](../menus.md), [Game UI](../ui.md) and [Settings and rebinding](../settings-and-rebinding.md).
