# Project teams and Smart routing

Open **Team** in a private project. Add existing agents or build a specialist. Save an optional goal, or leave it blank for ongoing work. The main chat and its sessions use the same roster. Each chat keeps its own transcript. Change the lead and reviewer in **Mission**. **Invite** still manages human collaboration.

## How work moves

- Smart routing in a normal chat can use the direct image path. A previous Auto owner alone does not force an orchestration run. Older solo Auto assignments without an explicit assignment marker are ambiguous. Save the team to make that intent permanent.
- Saving a team opts into the existing objective planner. It assigns tasks to members, supplies dependency results and runs reviews. Leadership and worker eligibility are separate. An Auto member uses an eligible provider from the project pool. Fixed members still need a supported, available adapter. A team with no eligible workers stops and explains why.
- Explicit Swarm uses the assigned roster for a shared discussion. It needs at least two active agents. The objective planner accepts text context up to 20,000 characters.
- Team roles and assigned skills come from reusable agent templates. Team notes, lessons, decisions and member memory use separate folders keyed by project family. **Open team notes** shows the shared folder. A member can retain notes using a memory block. Hand off shared work in the task result.
- Use a new project for a fresh context. Existing chat history remains. Files in the same working directory and authorized connectors remain accessible under normal tool permissions. Separate notes do not sandbox tools.

## Who leads, and where work runs (Mission)

- **Lead** and **Reviewer** list the project's own agents as well as models. A lead plans, hands out tasks and writes the answer; it takes a task itself only when no other agent of the project can. Picking an agent in the composer, or calling it "Director", does not make it the lead. The run says so.
- The planner gets each agent's role in one line, so it can choose by specialty.
- **Work runs**: Local and cloud, Local first, or Local only. Under Local first, cloud waits until a local attempt failed, unless you tick **Lead may give tasks to claude** (or codex). Then the lead can send a chosen task straight to that subscription, inside the cloud call limit. A model billed per call is never used this way.
- A review by another agent on the same model is marked as a second look, not an independent review.
- **Limits**: calls up to 2,000 and tokens up to 50,000,000 per run. **Continue** adds one more allowance to a run that ran out. **Continue by itself** does that a set number of times without asking (0 is off). Cloud calls are never extended.
- **What each agent really gets** shows the instructions, model, tools and what was left out with its size. Skills have room for 20,000 characters, or 60,000 on Claude and Codex.
- Every task lists the tools that really ran. "None" goes with the result to the next agent, the lead and the reviewer as unverified.

## Suggestions

With suggestions on, saving a goal or sending a Smart message can offer a missing specialty. The matcher checks profile names, roles and skill folders for weapons, shields, alchemy, mod research, gaps, animation, 3D modeling, video, sound, SEO and QA. This costs no model calls and cannot verify expertise. Add a matching agent or open the builder to review the proposed role, skills and connections. The created template is reusable. Its initial memory goes into this project. Review the retained prompt and send it after building.

Use **No, continue** for one request or dismiss the specialty for this project. Reset dismissed suggestions in **Team**. For other specialties use **Build a specialist** directly.

## Regression checks

Run AgentDeck.Smoke with --project-team, --team, --browser, --agent-chats and --routing separately. The plant prompt checks classification and planner selection without sending a generation request. Team transport checks use scripted providers.

A real local team can be checked without any cloud call: `AgentDeck.Smoke.exe --team-live <installed model>` runs three agents on it in a temporary folder. The first run of it showed that planning still used a flat memory estimate per token and gave a 12 GB model on a 16 GB card no room for a plan. Planning and chats now use the measured size, the same as admission.
