# 5. The quest

**You'll have:** R-7, a robot by the hut who has lost a golden gear; a conversation with choices; the gear at the end of the north-east path; a line on screen that says what to do; and a reward for bringing it back.

![R-7 at the hut asks for help; three answers to choose from](../../images/build-forest/quest-result.jpg)

**Time:** about 60 minutes. **Code:** one short script. **You need:** your project from [chapter 4](4-enemies.md), or a copy of `samples/Forest/guide/chapter-4`.

## 1. Somebody by the hut

1. In the **Assets** panel, click **Import...**, go to `samples/Forest/guide/starter-assets/quest`, and open **default-font**, **gear** and **pickup**.
2. Choose **Create > Character to Talk To**. It needs one more package, **Dialogue**. Click **Add and Create**.

The editor builds and starts again. Then there is **Talker**, a green capsule with a visor.

3. At the top of the Inspector, click its name and change it to `R-7`.
4. Set its **Position** to `-10`, `14`, `-3` and its **Rotation** to `0`, `60`, `0`. That's beside the door of the hut. Press **F** with the mouse over the view.
5. Make it a robot, as you did with the enemy: open **R-7** with its triangle, delete **Body** and **Visor**, and drag **robot** from Assets onto **R-7**. Set the robot's **Scale** to `0.5`, `0.5`, `0.5`, add the component `AnimationGraphPlayer`, and choose **robot.animgraph.data.json** for its **Graph**.
6. Under **ModelRenderer**, click the bar after **Tint**, type `#96CDFFFF` in the last field and press **Enter**. R-7 is older than you, and its paint has faded.

![R-7 beside the hut](../../images/build-forest/quest-1-robot.jpg)

The font you imported is for everything the game writes on the screen. A file called `default-font.ttf` in Assets is used by itself.

## 2. What R-7 says

A conversation is a graph, like the animations: each box is a line, a choice or a decision, and arrows lead from one to the next.

1. Click **R-7** in the Hierarchy and choose **Window > Dialogue**. The name `r-7` is filled in already. Click **New**. The conversation is made, and it is R-7's from now on.
2. Make the window larger: drag its title to the left, and its lower right corner out.

One number remembers how far the quest is: 0 is not asked yet, 1 is looking for the gear, 2 is done. The conversation, objects and scripts will all use it. So make that first:

3. On the right, click **Variables**, and then **Add Global**. Change its name, `flag`, to `quest`, and `false` to `0`.
4. Click **Node** to go back.

Now the first meeting:

5. Click the box **start**. On the right, change its **Id** to `hello` and press **Enter**. Set **Text** to `Beep! A visitor. I'm <b>R-7</b>.` and **Animation** to `wave`.
6. Drag from the small circle after **next** to an empty spot on the right, and choose **Add Choice**. A choice says something and offers answers. Fill it in:

   | Field | Value |
   |---|---|
   | **Id** | `ask` |
   | **Text** | `I lost my <color=gold>golden gear</color> in the forest, at the end of the path to the north-east. Could you find it?` |
   | **Option 1**, **Text** | `Sure, I'll look for it.` |
   | **Option 1**, **Set** | `quest = 1` |
   | **Option 2**, **Text** | `Is it dangerous out there?` |

7. Scroll down, click **Add Option**, and set its **Text** to `Not now.`
8. Drag from the circle after answer **1** to an empty spot on the right, and choose **Add Line**. **Id** `thanks`, **Text** `Wonderful! Follow the path, and come back when you have it.`, **Animation** `wave`.
9. Drag from the circle after answer **2** to a spot below that, and choose **Add Line** again. **Id** `danger`, **Text** `Red robots patrol the woods. They <i>hear</i> you run.`
10. Drag from the **next** of **danger** back onto **ask**. After that answer, R-7 asks again.

Answer 3 leads nowhere, and that's fine: there the conversation is over.

![The first meeting: hello leads to ask, and two answers lead on](../../images/build-forest/quest-2-first.jpg)

Try it at once: click **Preview** and **Play from Start**.

## 3. When you come back

So far R-7 greets you like a stranger every time. Let it look at the quest first.

1. Right-click an empty spot below **hello** and choose **Add Branch**. A branch goes the first way that is true. Set its **Id** to `start`.
2. Click **Add Case** twice, so that there are three. Set the three **If** fields:

   | | If |
   |---|---|
   | **Case 1** | `quest == 2` |
   | **Case 2** | `has("golden gear")` |
   | **Case 3** | `quest == 1` |

3. Right-click the title of **start** and choose **Set as Start**.
4. Drag from the circle after **else** onto **hello**.
5. Drag from the circle after **if quest == 2** to an empty spot, and choose **Add Line**. **Id** `after`, **Text** `My gears have never turned so smoothly. Beep!`
6. Drag from the circle after **if quest == 1** to a spot further down, and add another line. **Id** `waiting`, **Text** `Any luck with my gear? It's <i>very</i> shiny.`

And the moment you bring the gear. The game takes it from you, and gives you something for it:

7. Drag from the circle after **if has("golden gear")** to the space between those two, and choose **Add Choice**. **Id** `bring`, **Text** `Is that... my <color=gold>golden gear</color>?` In **Option 2**, click **Remove**. In **Option 1**, set **Text** to `Here you go.` and **Set** to `quest = 2`.
8. Drag from the circle after **Here you go.** and choose **Add Event**. An event tells the game to do something. Set **Id** to `take` and **Event** to `take`. Click **Add Parameter** and set it to `"golden gear"`, with the quotes.
9. Drag from its **next** and choose **Add Event**. Set **Id** and **Event** to `give`. Click **Add Parameter** twice: `"gold bolt"` and `3`.
10. Drag from its **next** and choose **Add Line**. **Id** `reward`, **Text** `Thank you, friend! Take these bolts. They make a punch count.`, **Animation** `wave`.

![The whole conversation, with the branch at the start](../../images/build-forest/quest-3-all.jpg)

At the top it should say **No issues**. If not, the **Issues** tab says where.

11. Close the window and press **Ctrl+S**. That saves the conversation, too.

## 4. A wave

The lines ask for an animation called `wave`. The graph doesn't have it yet.

1. Click **robot** under **R-7** and choose **Window > Animation Graph**.
2. Right-click the empty space to the right of **Entry**, choose **Add State Playing**, and then **Robot_Wave**. Change its **Name** to `Wave` (press **Enter**) and take the tick off **Loop**.
3. Right-click **Move**, choose **Add Transition**, and click **Wave**. Click **+ Condition** and name it `wave`.
4. Right-click **Wave**, choose **Add Transition**, and click **Move**. Tick **Exit time**.
5. Close the window and press **Ctrl+S**.
6. Press **Play** and walk to R-7: the hut is to the left. **E Talk** appears over its head. Press **E**. Go on with **E**, **Space** or a click. Then press **Stop**.

![The prompt over R-7](../../images/build-forest/quest-4-prompt.jpg)

The editor gave the prompt to **Player** when it made R-7. It's the component **InteractPrompt**, if you want other colours.

## 5. The golden gear

1. Choose **Create > Pickup**. A coin appears. Change its name to `Golden gear`.
2. Set its **Position** to `50`, `40`, `-64` and press **End**, so that it stands on the ground. That's behind the last enemy, at the end of the north-east path.
3. Under **Pickup**, set **Item** to `golden gear`, exactly as in the conversation. Tick **Press to take**, and set **Radius** to `2`.
4. Add the component `UsableWhen` and set its **Condition** to `quest == 1`. Before R-7 has asked for the gear, nobody can take it.
5. Add the component `Spin`. It comes with every new project, and turns the gear slowly.
6. Open **Golden gear** with its triangle, delete **Body**, and drag **gear** from Assets onto **Golden gear**.
7. Click **Golden gear** and press **F** with the mouse over the view.

![The golden gear among the trees](../../images/build-forest/quest-5-gear.jpg)

8. Click **Player** and add the component `ItemEffects`. Choose **pickup.wav** for its **Sound**. Whatever the player gets now makes a sound, and its name rises from their head.

## 6. What to do now

A player who comes back after a week won't remember any of this. Write it on the screen.

1. Choose **Create > UI > Quest Line**. A dark box appears in the top left corner of the view. In the Hierarchy it is under **HUD**, which is everything that lies on the screen while you play.
2. In the Inspector, click **Lines (1)** to open it, and click **+ Add** three times. Fill the four in:

   | | When | Text |
   |---|---|---|
   | [0] | `quest == 2` | (empty) |
   | [1] | `has("golden gear")` | `Bring the golden gear back to R-7` |
   | [2] | `quest == 1` | `Find the golden gear: follow the path to the north-east` |
   | [3] | (empty) | `Talk to R-7 at the hut` |

   ![The four lines of the quest line](../../images/build-forest/quest-6-lines.jpg)

The game asks from the top, and shows the first line that is true. The last one has no condition: it is for everything else. When the quest is done, the first one has no text, and the box disappears.

## 7. Bolts that count

R-7 promised that the bolts make a difference. That is this chapter's script.

1. Click **Player**, then **Add Script** and **Create script...** Name it `StrongerWithBolts` and click **Create**.
2. Click **Open It** when it's ready, replace everything in the file with this, and save it:

   ```csharp
   using Yeti;
   using Yeti.Dialogue;
   using Yeti.Gameplay;
   using Yeti.Scripting;

   namespace Forest;

   /// <summary>Makes the player's punch stronger once R-7 has the gear back.</summary>
   public sealed class StrongerWithBolts : Script
   {
       /// <summary>How much a punch takes with R-7's bolts.</summary>
       public float Damage = 40f;

       /// <summary>Runs 60 times a second.</summary>
       public override void OnFixedUpdate()
       {
           var quest = GetResource<DialogueVariables>().GetGlobal("quest").AsInt;
           if (quest == 2) Entity.Get<MeleeAttack>().Damage = Damage;
       }
   }
   ```

3. Press **Ctrl+S** in the editor, then **Ctrl+R**.

`DialogueVariables` holds the variables of all conversations, and `quest` is the one you made in step 2. A script can also set it, with `SetGlobal("quest", 1)`. So the conversation, the gear, the line on the screen and the script all look at the same number, and none of them has to know the others.

## 8. Play the quest

1. Press **Play**, or choose **Game > Build & Run**.
2. Talk to R-7 and say yes. Follow the path to the north-east, past two enemies or through them.
3. Take the gear with **E**, and bring it back.
4. Fight what is left: two punches are enough now.

## If it doesn't look right

| What you see | Why, and what to do |
|---|---|
| No **E Talk** over R-7 | Stand closer. Then look whether **R-7** has the component **Talk**, and **Player** has **InteractPrompt** |
| **E** does nothing | **Talk** has no **Dialogue**. Choose **r-7.dialogue.data.json** |
| R-7 greets you as a stranger again | **start** isn't the start: its title has no **>** before it. Right-click it and choose **Set as Start** |
| R-7 doesn't remember that you said yes | `quest` isn't declared as **Global**. Look at the **Variables** tab |
| The gear can't be taken | Have you said yes? Then compare the **Condition** of **UsableWhen**: two equals signs |
| R-7 doesn't see that you have the gear | The name must be the same everywhere: `golden gear`, in small letters, in **Pickup** and in the conversation |
| R-7 never waves | The condition in the graph must be named `wave`, as in the field **Animation** |
| The quest line always says the same | A line without a condition is above the others. Move it down with the arrows before it |
| The letters look like an old computer's | `default-font.ttf` isn't in Assets, or it came after the editor started. Press **Ctrl+R** |

You can always compare with the finished chapter: open `samples/Forest/guide/chapter-5` ([how](index.md#if-you-get-lost)).

## What's next

[Chapter 6: Menus and saving](6-menus.md) makes it a game you can close and come back to.

To know more about what you used: [Dialogue](../dialogue.md), [Talking and quests](../gameplay.md#talking-and-quests) and [Scripts](../scripts-and-data-assets.md).
