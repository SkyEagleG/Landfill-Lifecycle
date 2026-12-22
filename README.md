# Landfill Lifecycle
## V0.6 Beta Early Access · project preview

**Release status** — This page describes the Windows release candidate for Cities: Skylines II. Downloads and source are pending distribution review. There is no public installation link yet.

In the current build, the Nature Reserve reloaded with all 17 saved path connections in place. Removing one park while keeping another intact and recovering from interrupted construction still need in-game verification. Please keep a separate save before trying the beta when it becomes available.

Twenty years ago, you built a landfill on the edge of town. Now the city has grown around it. When it fills up, what happens to that land?

Close the landfill in place. Watch the cover go down in stages, leave the hill green, or turn it into a Meadow Park or Nature Reserve. The buried waste stays on site. A park can be removed, but the landfill stays closed.

**Make separate saves before grading and before park construction.** Treat closure as permanent and arrange replacement garbage collection and processing first. Test on a copy of your city.

### From landfill to green space

1. Select a full landfill and open Landfill Lifecycle. The default shortcut is Alt+G. Under Management, check eligibility and follow the preparation and grading prompts.
2. Start capping. The cover progresses through compacted clay, geomembrane, drainage aggregate, protective soil and vegetation. You can leave the green cap in place indefinitely.
3. Under Post-closure, choose Meadow Park for open grassland or Nature Reserve for woodland and trails. Select default template checks layouts and selects a plan. Review lets you jump between tabs. Customize walks you through the choices.
4. Check the plan and estimated costs, then choose Build. Keep the site selected and avoid saving or switching tools until final checks finish. A running city pauses briefly for paths and then resumes. Pause construction holds work separately. Continue construction can advance work while the city stays paused.
5. Connect the entrance to a public path or sidewalk. An internal trail does not guarantee public access.

### When a trail won't fit

The park needs a clear spot 10 metres across beside a trail for its leisure service. The ground there must slope no more than 5%. A walk can cross ground too steep for this spot. No surface painting is needed.

A green side means there is a route for a trail. The park still needs room for its service area. When redesigning, use Search more routes if the quick survey misses a route you want. A detailed search may take several minutes.

Try other trails checks different routes with your entrances. Find a buildable plan tries default settings and may move entrances or change optional features. Review the result before choosing Build or Rebuild. If no safe route fits, cancel the search and keep the existing park or green cap.

### Changing a park

Use the original landfill and open Post-conversion. Pause, disconnect external paths, let visitors leave and close active tools before changing a built park. Redesign within the same template. Remove the park first to switch types. One park fits each landfill, with up to two of each type per city. Build one at a time.

Abort asks for confirmation and attempts to remove incomplete work. Rebuilding removes the old layout first. City costs can remain after cancellation, and restoring an earlier layout can cost money again. If the mod cannot verify recovery, reload the pre-build save without saving over it. Construction cannot resume from a mid-build save.

### Compatibility and known limits

Development testing used Cities: Skylines II 1.7.0f1 on Windows. Some older grades lack the survey needed for parks. Searches on large or irregular sites can take several minutes. A Nature Reserve needs at least 2,000 square metres. Use recorded terrain and standard 2 metre paths for construction.

If capping pauses while an edit is visible, finish or cancel the edit, close the tool and choose Retry.

Each city has room for two Meadow Parks and two Nature Reserves. Each landfill can host one park.

Under Required time, Quicker is the shortest setting. Balanced takes three times as long and Realistic takes ten times as long.

If the ground dips between a dirt shoulder and the landfill, review both slopes near the edge named in the message. Alternatively, choose Skip grading to retain the existing terrain. A saved grade can still fail the final terrain check. Let the rollback finish before trying another layout.

For red clay and a satin black liner, install ExtraAssetsImporter and the optional Landfill Lifecycle surfaces before loading the city. Keep both installed for saves that use them. When planning a new cap, a missing clay surface uses dirt and a missing liner uses pavement. A cap started in an older version can keep its original layer order and materials after loading. Installing this pack does not replace those layers. The final grass uses the game’s own surface. Adjacent slopes may show differences in colour or brightness. The original landfill building remains.

The network override in Maintenance under Utilities is experimental. It targets the selected landfill. Existing paths, buildings and steep slopes can still block placement. Turn it off after use. Later edits can prevent safe park removal. Keep a backup before using it. Removing the mod from an active city has not been verified safe.

### Feedback and development

Please include your game and mod versions, template, site shape, active mods, optional assets, whether you reloaded, and steps to reproduce the issue. Include the panel message and a screenshot if possible. Remove personal paths from log excerpts.

Development and testing used AI assistance. The park system adapts work by jackwrichards from Placemaker. No separate Placemaker installation is required. My priorities are save compatibility, recovery and long-term maintenance. More conversion options and a replacement main building are possibilities for later updates.
