# Project teams and Smart routing

Open **Team** in a private project. Add existing agents or build a specialist. Save an optional goal, or leave it blank for ongoing work. The main chat and its sessions use the same roster. Each chat keeps its own transcript. Change the lead and reviewer in **Mission**. **Invite** still manages human collaboration.

## How work moves

- Smart routing in a normal chat can use the direct image path. A previous Auto owner alone does not force an orchestration run. Older solo Auto assignments without an explicit assignment marker are ambiguous. Save the team to make that intent permanent.
- Saving a team opts into the existing objective planner. It assigns tasks to members, supplies dependency results and runs reviews. Leadership and worker eligibility are separate. An Auto member uses an eligible provider from the project pool. Fixed members still need a supported, available adapter. A team with no eligible workers stops and explains why.
- Explicit Swarm uses the assigned roster for a shared discussion. It needs at least two active agents. The objective planner accepts text context up to 20,000 characters.
- Team roles and assigned skills come from reusable agent templates. Team notes, lessons, decisions and member memory use separate folders keyed by project family. **Open team notes** shows the shared folder. A member can retain notes using a memory block. Hand off shared work in the task result.
- Use a new project for a fresh context. Existing chat history remains. Files in the same working directory and authorized connectors remain accessible under normal tool permissions. Separate notes do not sandbox tools.

## Suggestions

With suggestions on, saving a goal or sending a Smart message can offer a missing specialty. The matcher checks profile names, roles and skill folders for weapons, shields, alchemy, mod research, gaps, animation, 3D modeling, video, sound, SEO and QA. This costs no model calls and cannot verify expertise. Add a matching agent or open the builder to review the proposed role, skills and connections. The created template is reusable. Its initial memory goes into this project. Review the retained prompt and send it after building.

Use **No, continue** for one request or dismiss the specialty for this project. Reset dismissed suggestions in **Team**. For other specialties use **Build a specialist** directly.

## Regression checks

Run AgentDeck.Smoke with --project-team, --team, --browser, --agent-chats and --routing separately. The plant prompt checks classification and planner selection without sending a generation request. Team transport checks use scripted providers.
