# Writing for the person

## What's new

`docs/WHATS-NEW.md` tells a person why to install a release. The GitHub release
shows its entry. Write it from the person's side, in the Fluent 2 tone.

1. **Read first.** Read every earlier entry for its form, and every commit
   since the last release's tag.
2. **Open with the reason to install,** in one sentence that names the two or
   three biggest gains.
3. **Start each point with what the person gains,** in bold. Then say what to
   select or type. Leave out how it works inside.
4. **Put the most important first,** both the sections and the points in them.
   Importance is how many people gain, and how much. Fixes come last.
5. **Claim only what is new.** Compare with the code of the last release, not
   only with the commit message. When a part of it already existed, claim only
   the rest.
6. **Cut what changes nothing for the reader:** internal work, sentences that
   repeat an earlier release, and how to upgrade. Keep a change that breaks a
   habit or a script.
7. **Give a number only when it was measured,** and use the names the window
   shows.

The newest release stands first, under `## pSyCo <version>`. Its points stand
under `###` headings that name a gain, and the entry ends with a link to the
full changelog.
[Gozler's What's new](https://github.com/SynoSoftware/gozler/blob/main/docs/WHATS-NEW.md)
shows the form.

The first release has no earlier one to compare with. Its entry says what pSyCo
does for the person, and it creates the file.
