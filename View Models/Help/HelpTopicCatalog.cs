using System;
using System.Collections.Generic;
using System.Linq;
using NPC_Plugin_Chooser_2.Models;

namespace NPC_Plugin_Chooser_2.View_Models.Help;

/// <summary>The ids the "?" buttons carry (<c>HelpButton.TopicId</c>).</summary>
public static class HelpTopicIds
{
    public const string PatchingMode = "patching-mode";
    public const string OutputMode = "output-mode";
    public const string TemplatedNpcs = "templated-npcs";
    public const string RecordOverrideHandling = "record-override-handling";
    public const string WigHandling = "wig-handling";
    public const string ConvertedWigHairColor = "converted-wig-hair-color";
    public const string AntlerHandling = "antler-handling";
    public const string WigAndHeadgear = "wig-and-headgear";
    public const string MarkingByHand = "marking-by-hand";
    public const string PublishForwardedOutfits = "publish-forwarded-outfits";
    public const string WhatIsCopied = "what-is-copied";
    public const string WigsAndRuntimeOutfits = "wigs-and-runtime-outfits";
}

/// <summary>
/// All help topics, as data. The texts are the user-facing explanation of each advanced setting;
/// the README may go deeper. See <see cref="HelpTopic"/> for the markup and for the guard test
/// that ties each topic to the enums it describes.
///
/// <para>When you change a watched option or text, the guard test tells you which topic to
/// review. Review its text and its README section, then copy the new fingerprint the test prints
/// into <see cref="HelpTopic.ReviewedFingerprint"/>.</para>
/// </summary>
public static class HelpTopicCatalog
{
    private static readonly HelpPicture[] None = Array.Empty<HelpPicture>();
    private static readonly string[] NoTexts = Array.Empty<string>();

    public static IReadOnlyList<HelpTopic> All { get; } = new[]
    {
        new HelpTopic(HelpTopicIds.PatchingMode, "H1", "Patching Mode",
            """
            **Patching Mode** decides which version of each NPC the patcher starts from.

            **Create and Patch.** Starts from the NPC as your load order has it now and changes only how the NPC looks. Changes other mods make to the NPC, such as to its inventory, are kept. Put the output plugin at the end of your load order. Pick this unless you have a reason not to.

            **Create.** Copies each NPC straight from the appearance mod you picked and ignores the rest of your load order. The output behaves like any appearance mod you download: put its plugin high in the load order and let its files win. Where another mod also changes the NPC, that mod's record still wins, so you must forward the face yourself, by hand or with Synthesis FaceFixer.

            The wig and antler settings under Head Editing have no effect in Create mode with Output Mode ESP (NPC records).
            """,
            None,
            new[] { typeof(PatchingMode) }, NoTexts,
            "Output Settings", "2962077C1C539379"),

        new HelpTopic(HelpTopicIds.OutputMode, "H2", "Output Mode",
            """
            **Output Mode** decides how the new look reaches the game.

            **ESP (NPC records).** The look is written into the NPC's own record in the output plugin. Nothing else is needed in game. Pick this unless you have a reason not to.

            **SkyPatcher.** The output plugin holds a stand-in copy of each chosen look, and a SkyPatcher .ini copies it onto the NPC when the game starts. Needs SkyPatcher. It can conflict with other mods that change looks at run time, such as RSV or SynthEBD. Do not combine it with Wig Handling Mode "Forward To Outfit": some NPCs then appear without their outfit.

            **Recast.** Like SkyPatcher, but Recast applies the look. Needs Recast. Recast changes the face, head parts, skin, height, weight, hair color and whether the NPC is male or female. It never changes an NPC's race, and it cannot hand out outfits or keywords. That is what the "Recast Mode" setting is for. It appears under Output Mode once you pick Recast:

            - **Hybrid (SkyPatcher for race, outfits, keywords)** (needs Recast and SkyPatcher). Recast applies the face; a SkyPatcher .ini applies race, outfits and keywords.
            - **Recast only.** Outfits and keywords are left out, so Include Outfits, Wig Handling Mode "Forward To Outfit" and a mod's keywords have no effect. NPCs whose race change would give them a broken body are rejected before the run.
            - **Patch Priority:** when two Recast patches change the same NPC, the higher number wins. Replacer mods usually use 100.

            **Which one?** ESP, almost always. SkyPatcher and Recast change NPCs while the game runs. That adds one more place where two mods can fight over the same NPC, which a plugin that N.P.C.2 has already merged does not have. Pick SkyPatcher or Recast only if you strongly prefer patching at run time, or if your output has more masters than one plugin allows and you do not want it split into several plugins.
            """,
            None,
            new[] { typeof(OutputBackend), typeof(RecastMode) },
            new[] { HandlingModeDisplay.SkyPatcherForwardToOutfitWarning },
            "Output Mode and Recast", "BF9055064F3C2F86"),

        new HelpTopic(HelpTopicIds.TemplatedNpcs, "H3", "Templated NPCs",
            """
            Some NPCs have no face of their own. They copy it from another NPC, their **template**. The NPCs tab marks them with a Template icon. Example: Captain Hargar copies the face of a Blackblood Marauder.

            **Use the template's appearance** (default). Hargar shows whatever face the Blackblood Marauder has. A face you pick for Hargar himself is ignored in game, although his mugshot still shows your pick.

            **Give each NPC its own copy.** Your pick for Hargar is applied to Hargar. Pick this when:

            - you want a templated NPC to use a different appearance mod than its template. Example: the Blackblood Marauder from one mod and Captain Hargar from another;
            - several NPCs copy the same template and you want them to look different from each other.

            This adds one copy of the face files for each such NPC.

            NPCs whose face the game picks at random from a leveled list (many guards and bandits) have no fixed face to copy. They keep copying either way.

            On the Mods tab the same dropdown appears for mods that contain templated NPCs. "Default" there means: use the value from the Settings tab.
            """,
            new[]
            {
                new HelpPicture("H3-templated-npcs.jpg",
                    "Hargar picked from High Poly NPC Overhaul - Skyrim Special Edition 2.0 by Zhalroth; the Marauder " +
                    "picked from Nordic Faces - Immersive Characters Overhaul by The Community and deletepch.",
                    ColumnLabels: new[] { "Captain Hargar", "Blackblood Marauder, his template" },
                    RowLabels: new[] { "Use the template's appearance", "Give each NPC its own copy" }),
            },
            new[] { typeof(TemplateHandlingMode) }, NoTexts,
            "Templated NPCs (Per-Mod)", "BA546F48236DD3D3"),

        new HelpTopic(HelpTopicIds.RecordOverrideHandling, "H4", "Record Override Handling",
            """
            Most appearance mods bring their own new records (skins, head parts, tints). Those are always carried over. A few mods also **change a record that already exists** in the game or in another mod. This setting decides what happens to those changes.

            Example: Moonpath to Elsweyr gives the pirate Skullcat an outfit with a cap. The Project ja-Kha'jay addon for Moonpath gives Skullcat a new head and changes that outfit, so that he wears a cap made for the new head. With Ignore the changed outfit is left out: Skullcat gets the new head and Moonpath's old cap, which covers his ears. With Include he wears the addon's cap, ears and earring out, as the mod's author meant.

            Include Outfits does not fix this. Skullcat already points to the right outfit; it is the outfit's contents that the mod changed.

            **Ignore** (default). The changes are left out. Right for almost every mod. If NPCs from one mod look wrong in game, set that mod to Include.

            **Include.** The changes go into the output. How depends on Patching Mode:

            - **Create and Patch:** only what the mod changed is copied. N.P.C.2 compares the mod's version of the record with the original and writes just the differences onto the version your load order ends up with. If another mod changed other parts of the same record, those changes stay. Example: the Moonpath addon swaps only the cap in Skullcat's outfit, so the output swaps the cap and keeps anything else another mod put in that outfit.
            - **Create:** the mod's whole version of the record is copied, exactly as the mod has it. Other mods' changes to that record are not in the copy.

            **Include As New.** The changed record is copied as a new record and the NPC is pointed at the copy. Pick this when two appearance mods change the same record in different ways.

            There are a few known cases where Override Handling matters. N.P.C.2 finds them automatically when it analyzes an appearance mod, and asks you how to handle that mod. In all other cases, leave it on Ignore unless you're troubleshooting or you know what you're doing. Include makes patching slower.

            With Include or Include As New, more controls appear:

            - **Include All:** skip the search and copy *every* changed record in the mod's plugins. The search copies only the changes that affect the NPCs you picked from this mod. Include All also copies changes that belong to NPCs you did **not** pick. Example: you pick only J'zargo from Project ja-Kha'jay. The search copies the two head-part lists his head parts refer to. Include All also copies the mod's change to Kesh the Clean's outfit, although you did not pick Kesh from this mod. Use it only when the search misses a change you need.
            - **Override Roots:** which fields of the NPC record the search may start from. By default the fields that carry appearance: race, skin, face texture, hair color, head parts, outfits, template. Tick more only when a mod's changes sit somewhere else.
            - **Appearance records only** (Mods tab): keep only changes to records that decide how an NPC looks (armor and its parts, textures, head parts, hair colors, races, outfits). Other changes are left out.
            """,
            new[]
            {
                new HelpPicture("H4-override-handling.jpg",
                    "Skullcat. Project ja-Kha'jay- Moonpath to Elsweyr Khajiit Overhaul by SassiestAssassin, on Moonpath " +
                    "to Elsweyr SSE by MuppetPuppet and An_Old_Sock. The cap with Ignore is Moonpath's own.",
                    ColumnLabels: new[] { "Ignore", "Include" }),
            },
            new[] { typeof(RecordOverrideHandlingMode) }, NoTexts,
            "Record Override Handling", "FF8756C205E77B64"),

        new HelpTopic(HelpTopicIds.WigHandling, "H5", "Wig Handling",
            """
            Some mods give an NPC hair as a **wig**: an armor piece worn in the hair slot. It sits either in the NPC's outfit or in the NPC's skin. It looks right with the mod alone. But when another mod changes the outfit or the skin, the wig is removed with it, and the NPC is bald or shows other hair. Example: Auri (Foxglove) has a red bob that is a wig. Change her outfit and the bob is gone.

            **Forward To Skin.** A wig in the outfit is moved into the NPC's skin, so it shows whatever the NPC wears. A mod that replaces the NPC's skin (for example Racial Skin Variance) removes the wig along with the rest of the original skin. If the mod gives the NPC no skin of its own, there is nothing to move the wig into, and it is added to the outfit instead, as under Forward To Outfit.

            **Forward To Outfit.** The outfit the NPC really wears in game is copied and the wig is added to the copy. A mod that hands out outfits while the game runs replaces the whole outfit, and the wig is removed along with it. Two kinds of file do that: a SPID outfit file, and a SkyPatcher file with an `outfitDefault` line. With ESP output, a SPID outfit for the NPC is worn and the wig is gone. With SkyPatcher output, SPID sometimes stands aside, so the NPC keeps the wig but never wears the SPID outfit. Which of the two happens depends on your plugins, so do not rely on either. If the wig must always show, choose Forward To Skin or Convert To Headparts.

            Do not use Forward To Outfit with Output Mode SkyPatcher: SkyPatcher assigns the copied outfit to the NPC, but the game does not always put it on. Some NPCs then stand there without clothes, with the outfit unworn in their inventory. Which NPCs are affected changes from one playthrough to the next, and N.P.C.2 cannot detect it.

            **Convert To Headparts.** The wig armor is dropped and the wig becomes the NPC's real hair, built into the face file. Neither an outfit change nor a skin change removes it, helmets hide it like normal hair, and HDT-SMP hair physics is preserved. Its color is set by a separate setting, "Converted Wig Hair Color", which appears next to this one once Convert To Headparts is chosen; it has its own ?. A wig from the outfit that cannot be converted safely is forwarded to the skin instead; a wig that is already in the skin then stays there.

            **Leave As Is** (default). N.P.C.2 does not change how the wig is delivered: the output has it where the mod's author put it. A wig in the skin is written with the skin. A wig in the outfit is written only if Include Outfits is on; with it off, the mod's outfit is not carried over, so neither is its wig.

            **Which one?** Convert To Headparts is the only mode that neither kind of mod can undo. Forward To Skin is safe if you use mods that hand out outfits but none that swap skins. Forward To Outfit is safe the other way round.

            **If another mod replaces the outfit.** Before each run N.P.C.2 checks whether a SPID or SkyPatcher outfit file would replace an outfit that carries a wig. If so, it lists the NPCs and asks what to do with the wig (press ? in that window). On the NPCs tab, a selected mugshot with this conflict has a green border with orange diagonal stripes instead of the plain green one. If you turn on Include Outfit for such an NPC, N.P.C.2 asks first, because that outfit may never be worn.

            On the Mods tab the dropdown appears only for mods in which wigs were found. These settings have no effect in Create mode with Output Mode ESP (NPC records).
            """,
            new[]
            {
                new HelpPicture("H5-wig-handling.jpg",
                    "Auri. The outfit change replaces her whole outfit, as a mod that hands out outfits does. " +
                    "Foxglove - Auri Replacer - Visual Overhaul by Disclova.",
                    ColumnLabels: new[] { "Mod alone", "Forward To Skin", "Forward To Outfit", "Convert To Headparts" },
                    RowLabels: new[] { "Her own outfit", "After an outfit change" }),
            },
            new[] { typeof(WigHandlingMode) },
            new[] { HandlingModeDisplay.SkyPatcherForwardToOutfitWarning },
            "Head Editing (wigs & antlers)", "37AE3ADA118B30DF"),

        new HelpTopic(HelpTopicIds.ConvertedWigHairColor, "H6", "Converted Wig Hair Color",
            """
            This only matters for wigs handled with **Convert To Headparts**, so the setting appears only once that is chosen: in Settings when it is the default Wig Handling Mode or any mod's own, on the Mods tab for each mod that uses it.

            Many wigs are made with a dark stand-in color, because their authors expect RaceMenu to recolor a worn wig with the NPC's hair color in game. Without RaceMenu you see the stand-in color. Example: the Forsworn Briarheart's wig from High Poly NPC Overhaul is black; with RaceMenu installed the game shows it auburn.

            A converted wig is no longer worn, so RaceMenu cannot recolor it. N.P.C.2 can put the NPC's hair color into the wig instead:

            **Auto (follow RaceMenu)** (default). The converted wig gets the NPC's hair color only if all three are true: RaceMenu is installed, its hair-slot tint setting is on, and the wig uses a body slot that setting covers (the hair slots, in RaceMenu's standard settings file; without that file RaceMenu covers only slot 30, and Auto follows it). The result is what your game showed for the worn wig: for the Briarheart, auburn with RaceMenu and black without.

            **On.** The converted wig always gets the NPC's hair color.

            **Off.** The converted wig keeps the color it came with.

            **One mod:** the same dropdown on the Mods tab ("Default" means: use the Settings value).

            **One NPC:** open the NPC's 3D preview, switch between Auto, On and Off to see each result, and tick **Keep for this NPC**. Example: Auri's bob is made bright orange. With RaceMenu the game shows it dark red, and so does Auto. If you prefer the orange, set Off and keep it for Auri. Her wig badge then turns half green. "Clear kept wig hair color" in the right-click menu removes the choice.

            The NPC's own choice wins over the mod's, and the mod's wins over the Settings value.

            "Preview worn wigs the way RaceMenu tints them" is a different setting. It changes only mugshots and the 3D preview of wigs that are *not* converted, never the output.
            """,
            new[]
            {
                new HelpPicture("H6-wig-hair-color.jpg",
                    "The Briarheart from High Poly NPC Overhaul - Skyrim Special Edition 2.0 by Zhalroth; Auri from " +
                    "Foxglove - Auri Replacer - Visual Overhaul by Disclova.",
                    ColumnLabels: new[]
                    {
                        "Mod alone, no RaceMenu", "Mod alone, RaceMenu", "Auto, no RaceMenu", "Auto, RaceMenu",
                    },
                    RowLabels: new[] { "Forsworn Briarheart", "Auri" }),
            },
            new[] { typeof(WigHairTintMode) }, NoTexts,
            "Why converted wigs need a hair color", "50049961D150612D"),

        new HelpTopic(HelpTopicIds.AntlerHandling, "H7", "Antler Handling",
            """
            Some mods put antlers, horns or similar extras on an NPC's head. They can sit in the NPC's outfit, in the NPC's skin, or in the face itself as a head part. Example: Children of the Green gives Dervenin a pair of horns.

            **Forward To Skin.** The antlers are moved into the NPC's skin, so they show whatever the NPC wears.

            **Forward To Outfit.** The outfit the NPC really wears in game is copied and the antlers are added to the copy.

            **Convert To Headparts.** Antlers carried in the outfit or the skin become head parts, baked into the NPC's face, so no outfit can take them off. Antlers that are already head parts stay as they are. An NPC whose antlers can't be converted safely gets Forward To Skin instead.

            **Remove.** The antlers are taken off the NPC in all three places. Pick this if you like a mod's face but not its antlers. Antlers inside an outfit that N.P.C.2 does not carry over cannot be removed.

            **Leave As Is** (default). N.P.C.2 does not change how the antlers are delivered: the output has them where the mod's author put them. Antlers in the outfit are written only if Include Outfits is on; with it off, the mod's outfit is not carried over, so neither are its antlers.

            A mugshot whose antlers will be removed carries the No Antlers badge.

            **Antlers lost in game.** When an installed SPID or SkyPatcher file gives the NPC a different outfit, antlers left in the mod's outfit are lost with it. The 3D preview says so and offers a Remedy: Convert to Headparts or Forward to Skin, for This NPC or the Whole Mod. A remedy for one NPC can be undone from the preview.

            **Antlers N.P.C.2 did not recognize** stay on. Tick those yourself: in the NPC's 3D preview, **Set Antler Head Parts** lists every head part. Tick one, and Remove takes it off. Example: Ordinary People gives Faendal horns that N.P.C.2 does not recognize by itself. Tick them in the list and they are removed.

            **Tip:** this was made for antlers, but it works for any part of the head. Tick any head part in that list, and Remove takes it off as if it were an antler.

            On the Mods tab the dropdown appears only for mods in which antlers were found. These settings have no effect in Create mode with Output Mode ESP (NPC records).
            """,
            new[]
            {
                new HelpPicture("H7-antler-handling.jpg",
                    "Dervenin. Children of the Green - A Bosmer NPC Overhaul by SassiestAssassin.",
                    ColumnLabels: new[] { "Mod alone", "Antler Handling Mode Remove" }),
            },
            new[] { typeof(AntlerHandlingMode) }, NoTexts,
            "Head Editing (wigs & antlers)", "451D9C5FE84FF718"),

        new HelpTopic(HelpTopicIds.WigAndHeadgear, "H8", "Wig and headgear on the same slot",
            """
            With Wig Handling Mode **Forward To Outfit**, the wig is added to the outfit the NPC wears. The same happens with **Forward To Skin** for an NPC whose appearance record has no skin to carry the wig. If that outfit already holds a helmet or hood that uses the same body slot, the game shows only one of the two.

            N.P.C.2 finds these NPCs before the run and asks what to do:

            **Continue (forward the wig).** The wig is added as asked. Either the headgear or the wig will not show.

            **Continue (omit the wig).** The wig is left out for these NPCs. They keep their headgear and have no wig.

            **Convert to Headparts.** The wig becomes part of the head for these NPCs and stays under the headgear like normal hair.

            **Cancel run.** Nothing is written.

            Tick **Remember this choice for these NPCs** to stop being asked about them. A remembered answer is used only while the wig and the headgear still collide; each run forgets the answers it no longer needs. To forget all of them at once, press **Clear remembered wig choices** in Settings under Head Editing. In the NPC list these NPCs show red hatches on their selection indicator.
            """,
            None,
            new[] { typeof(WigHeadgearChoice) },
            new[]
            {
                VM_WigHeadgearConflictWindow.WindowTitle, VM_WigHeadgearConflictWindow.ExplanationText,
                VM_WigHeadgearConflictWindow.CancelButtonText, VM_WigHeadgearConflictWindow.RememberText,
                VM_WigHeadgearChoiceReset.FormatButtonText(0),
            },
            "Validation Prompt", "805EB76E2B72C316"),

        new HelpTopic(HelpTopicIds.MarkingByHand, "H9", "Marking wigs and antlers by hand",
            """
            N.P.C.2 finds most wigs and antlers by itself. When it misses one or marks the wrong thing, correct it in the NPC's **3D preview**:

            **Set Wig Meshes** lists the hair meshes carried in the NPC's skin. Tick one to mark it as a wig; untick a row marked "auto" if it is not a wig.

            **Set Antler Head Parts** lists the NPC's head parts. Tick one to have it removed. Where antlers are built onto the hair, they can be ticked alone and the hair stays. Example: Ordinary People gives Faendal a pair of horns that N.P.C.2 does not recognize as antlers. Tick them here, set the mod's Antler Handling Mode to Remove, and Faendal has no horns.

            **Tip:** the list shows every part of the head, not only antlers. You can remove any of them this way.

            The two **Scope** settings (Manual Wig Designation Scope and Manual Antler Block Scope, in Settings under Head Editing) decide how far such a mark reaches:

            - **All NPCs (any mod)** (default): wherever that mesh or head part appears.
            - **Same mod only:** only in the mod where you marked it.
            - **Specific NPC(s) only:** only on the NPCs you marked it on.

            A mark only says "this is a wig" or "this is an antler". What happens to it is still decided by the mod's Wig Handling Mode and Antler Handling Mode.
            """,
            new[]
            {
                new HelpPicture("H9-marking-by-hand.jpg",
                    "Faendal. Ordinary People - NPC Overhaul by KaruraWasabi.",
                    ColumnLabels: new[] { "Mod alone", "Horns ticked in Set Antler Head Parts, Remove" }),
            },
            new[] { typeof(AntlerBlockScope) }, NoTexts,
            "Correcting what counts as a wig or an antler", "71619A4ED02067D3"),

        new HelpTopic(HelpTopicIds.PublishForwardedOutfits, "H10", "Publish forwarded outfits",
            """
            This matters only with Wig or Antler Handling Mode **Forward To Outfit**.

            Some NPCs do not get their outfit from a plugin. SkyPatcher or SPID hands it to them when the game loads, and that replaces the outfit to which N.P.C.2 added the wig or antlers.

            **On** (default). For exactly those NPCs N.P.C.2 writes its own SkyPatcher or SPID entry that points at the outfit carrying the wig, so the wig survives. Nothing is written for other NPCs.

            **Off.** Those NPCs are only listed as warnings in the patch log, and their wig or antlers will most likely not show in game.
            """,
            None,
            Array.Empty<Type>(), NoTexts,
            "Head Editing (wigs & antlers)", "E3B0C44298FC1C14"),

        new HelpTopic(HelpTopicIds.WhatIsCopied, "H11", "What N.P.C.2 takes from this mod",
            """
            **Merge Dependencies.** Copies the records an NPC's look needs (skin, head parts and so on) into the output plugin.

            - Turn it **on** for plugins you do not plan to keep in your load order, such as pure appearance replacers.
            - Leave it **off** for mods that *define* an NPC and stay in your load order: new lands, quest mods and the like. Example: Legacy of the Dragonborn. With it on, a large part of that mod would be copied into the output.

            **Copy Assets.** Copies the mod's meshes and textures into the output folder. The face files are always copied.

            - **On:** the output stands alone. You can disable the appearance mod, or keep it outside your mod manager or in a separate one. It needs much more disk space, because the files exist twice.
            - **Off:** the output is small, but it is then up to you to make sure that the N.P.C.2 output wins all conflicts and that every mod it takes files from stays enabled in your mod manager.

            **Include Outfits.** Also carries the outfits this mod gives its NPCs. A SkyPatcher or SPID file can still replace the outfit in game; the previews show an orange warning when that happens.

            **Handle Injected Records.** Also looks for records the mod has placed inside another plugin's ID range. Few mods need it and it slows patching.

            N.P.C.2 sets Merge Dependencies and Handle Injected Records for you when it reads the mod. A **purple** label means it changed the value from the usual one. Change these by hand only if the output plugin lists masters you did not expect.
            """,
            None,
            Array.Empty<Type>(), NoTexts,
            "Per-Mod Settings", "E3B0C44298FC1C14"),

        new HelpTopic(HelpTopicIds.WigsAndRuntimeOutfits, "H12", "Wigs and outfits handed out in game",
            """
            Some mods hand out outfits while the game runs. Two kinds of file do that: a SPID outfit file, and a SkyPatcher file with an `outfitDefault` line. Such a file replaces the NPC's **whole** outfit. If the NPC's wig is in the outfit, the wig goes with it.

            A wig is in the outfit when the mod put it there and Include Outfits carries the outfit over, or when Wig Handling Mode is Forward To Outfit.

            N.P.C.2 finds these NPCs before each run and asks what to do with the wig:

            **Continue (the wig may be lost).** The wig stays in the outfit. Where the other mod's outfit is worn, the NPC has no wig.

            **Forward the wig to the skin.** The wig is moved into the NPC's skin, which no outfit replaces. If the mod gives the NPC no skin of its own, the wig is added to the outfit the NPC really wears instead.

            **Convert to Headparts.** The wig becomes part of the head for these NPCs, so no outfit can take it away.

            **Cancel run.** Nothing is written.

            With Patching Mode Create and Output Mode ESP (NPC records) only Continue and Cancel are offered, because wig handling does not run there.

            Sometimes the window says that SPID currently leaves the NPC's outfit alone. That can change with another outfit, a script or a SPID update, so N.P.C.2 asks all the same.

            Tick **Remember this choice for these NPCs** to stop being asked about them. A remembered answer is used only while the other mod's file still names the NPC. To forget all answers at once, press **Clear remembered wig choices** in Settings under Head Editing.

            **On the NPCs tab:** a selected mugshot with this conflict has a green border with orange diagonal stripes instead of the plain green one. Its tooltip names the other mod's file. The border is updated when you select the mugshot again, not while you change other settings.

            **When you turn on Include Outfit for one NPC** (right-click the NPC in the list, Include Outfits, "Always include the outfit") and another mod hands that NPC an outfit in game, N.P.C.2 asks first. The outfit you include, with any wig or antlers in it, may never be worn. Choose Yes to include it anyway.
            """,
            None,
            new[] { typeof(RuntimeOutfitWigChoice) },
            new[]
            {
                VM_RuntimeOutfitWigWindow.WindowTitle, VM_RuntimeOutfitWigWindow.ExplanationText,
                VM_RuntimeOutfitWigWindow.CannotConvertText, VM_RuntimeOutfitWigWindow.CancelButtonText,
                VM_RuntimeOutfitWigWindow.RememberText, IncludeOutfitRuntimeCheck.Title,
                VM_WigHeadgearChoiceReset.FormatButtonText(0),
            },
            "Validation Prompt", "56FE845EEDA9F1B2"),
    };

    /// <summary>The topic with this id; throws for an unknown id, which is a programming error.</summary>
    public static HelpTopic Get(string id) =>
        All.FirstOrDefault(t => t.Id == id)
        ?? throw new ArgumentException($"No help topic with id '{id}'.", nameof(id));
}
