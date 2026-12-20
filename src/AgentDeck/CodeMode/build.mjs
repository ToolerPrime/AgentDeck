import {build} from 'esbuild';
import fs from 'node:fs';
const dir='node_modules/@cloudflare/codemode/';
await build({entryPoints:['adapter.js'],bundle:true,minify:true,platform:'neutral',mainFields:['module','main'],outfile:'runtime.js',target:'es2020',
  banner:{js:'/*\n'+[dir+'LICENSE','node_modules/acorn/LICENSE'].map(x=>fs.readFileSync(x,'utf8')).join('\n')+'\n*/'},
  plugins:[{name:'local-only',setup(b){
    b.onResolve({filter:/^cloudflare:workers$/},()=>({path:'unused',namespace:'workers'}));
    b.onLoad({filter:/.*/,namespace:'workers'},()=>({contents:'export class DurableObject{};export class RpcTarget{};export class WorkerEntrypoint{}'}))
  }}]});

