import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';
import test from 'node:test';
const html=readFileSync(new URL('../src/Housekeeper.Windows/wwwroot/index.html',import.meta.url),'utf8');
const code=html.slice(html.indexOf('function selectedJunk()'),html.indexOf('async function loadSpace('));
function fixture() {
  const el=()=>({children:[],textContent:'',disabled:false,checked:false,
    append(...items){this.children.push(...items);},replaceChildren(...items){this.children=items;},
    addEventListener(name,fn){this[name]=fn;}});
  const nodes=Object.fromEntries(['cleanList','cleanStatus','cleanMove','cleanScan'].map(k=>[k,el()]));
  const calls=[];
  const data=Array.from({length:40},(_,i)=>({id:'id'+i,name:i===0?'A&B <review>.tmp':'temp'+i+'.tmp',sizeBytes:12}));
  let scan=async()=>({reviewId:'A',items:data,message:'40 candidates'});
  let move=async()=>({message:'Moved 2'});
  const document={getElementById:k=>nodes[k],createElement:()=>el(),createTextNode:s=>({textContent:s}),
      querySelectorAll:sel=>nodes.cleanList.children.map(row=>row.children[0]).filter(box=>!sel.includes(':checked')||box.checked)};
  let c=vm.createContext({document, IS_DEMO:false,fmt:n=>n+' B',go:()=>{},
    api:async(path,body)=>{calls.push({path,body}); return (path.endsWith('/scan')?scan:move)();}});
  vm.runInContext('let cleanReview=null,cleanBusy=false;'+code,c);
  return {c,nodes,calls,data,setScan:f=>scan=f,setMove:f=>move=f};
}
test('visible checkbox selection is exactly the submitted decision',async()=>{
  const {c,nodes,calls}=fixture(); await c.scanJunk();
  assert.equal(nodes.cleanList.children.length,40); assert.equal(nodes.cleanMove.disabled,true);
  assert.equal(nodes.cleanList.children[0].children[1].textContent,'A&B <review>.tmp');
  for(const i of [1,37]) {const box=nodes.cleanList.children[i].children[0]; box.checked=true; box.change();}
  assert.equal(nodes.cleanMove.disabled,false); await c.quarantineAll(); await c.quarantineAll();
  const moves=calls.filter(x=>x.path.endsWith('/quarantine'));
  assert.equal(moves.length,1); assert.deepEqual(JSON.parse(JSON.stringify(moves[0].body)),{reviewId:'A',ids:['id1','id37']});
  assert.equal(nodes.cleanMove.disabled,true); assert.equal(nodes.cleanStatus.textContent,'Moved 2');
});
test('failed scan clears old decisions and reports failure instead of findings',async()=>{
 const {c,nodes,setScan,calls}=fixture(); await c.scanJunk();
 nodes.cleanList.children[0].children[0].checked=true;
 setScan(async()=>{throw Error('offline')}); await c.scanJunk(); await c.quarantineAll();
 assert.equal(nodes.cleanList.children.length,0); assert.equal(nodes.cleanMove.disabled,true);
 assert.match(nodes.cleanStatus.textContent,/No files moved/); assert.equal(calls.length,2);
});
test('double submit or lost action response cannot replay a move; outcome stays unconfirmed',async()=>{
 const {c,nodes,setMove,calls}=fixture(); await c.scanJunk(); nodes.cleanList.children[0].children[0].checked=true;
 let reject; setMove(()=>new Promise((_,no)=>{reject=no})); const first=c.quarantineAll(); await c.quarantineAll();
 reject(new Error('closed')); await first; await c.quarantineAll();
 assert.equal(calls.filter(x=>x.path.endsWith('/quarantine')).length,1);
 assert.match(nodes.cleanStatus.textContent,/could not be confirmed/); assert.equal(nodes.cleanMove.disabled,true);
});
