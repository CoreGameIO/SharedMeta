# Skills for AI assistants

Instructions for typical tasks in a game built on SharedMeta, in the `SKILL.md` format. They are for your game project and are not needed to use the framework.

| Skill | For |
|---|---|
| [sharedmeta-smooth-upgrade](./sharedmeta-smooth-upgrade/SKILL.md) | A release that changes state, configs or methods while players on the old client are still online |

**To use one,** copy its folder to where your assistant looks for skills, for example `.claude/skills/` in the game repository, and commit it. An assistant without support for skills can be given the file as an ordinary instruction.

The general reference for assistants is [`SharedMeta-AI.md`](../com.coregame.sharedmeta/SharedMeta-AI.md).

Take the skills from the tag of the SharedMeta version you use: they describe the behaviour of that version.
