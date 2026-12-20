import {runCode} from "@cloudflare/codemode";
// Runs inside AgentDeck's per-call, resource-limited Jint VM. Only task tools are injected.
globalThis.deckRun = code => runCode({code,providers:[],executor:{
  async execute(source) {
    const fn = (0,eval)("("+source+"\n)");
    return {result:await fn()};
  }
}}).then(({result})=>result);
