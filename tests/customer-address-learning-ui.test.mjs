import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import vm from 'node:vm';
import {fileURLToPath} from 'node:url';

const root=path.resolve(path.dirname(fileURLToPath(import.meta.url)),'..');
const customers=fs.readFileSync(path.join(root,'src/AnisePOS.Api/wwwroot/customers.js'),'utf8');
const start=customers.indexOf('function editAddress(target,address){');
const end=customers.indexOf('function editCustomer(target)',start);
assert.ok(start>0&&end>start);
function node(tag,text){return {tag,textContent:text||'',checked:false,children:[],append(...items){this.children.push(...items)},replaceChildren(...items){this.children=[...items]}}}
function inputs(rootNode){return rootNode.children.flatMap(child=>[...(child.tag==='input'?[child]:[]),...inputs(child)]);}
function setup(existing=null,streetLearned=true){
  const target=node('div'),calls=[],signals=[],messages=[];
  const context={selected:'customer',node,FormData:class{constructor(form){return inputs(form).filter(x=>x.name&&x.name!=='independentlyEntered').map(x=>[x.name,x.value])}},
    api:async(path,options)=>{calls.push({path,options});return {streetLearned}},
    open:async()=>{},$ :()=>({click(){}}),message:text=>messages.push(text),renderProfile:()=>{},
    localStorage:{setItem:(...args)=>signals.push(args)}};
  vm.createContext(context);vm.runInContext(customers.slice(start,end),context);
  context.editAddress(target,existing);
  const form=target.children.find(x=>x.tag==='form');
  return {form,calls,signals,messages,inputs:inputs(form)};
}
test('Customer Management submits explicit independent-entry choice and invalidates POS cache',async()=>{
  const view=setup();
  const checkbox=view.inputs.find(x=>x.name==='independentlyEntered');
  assert.ok(checkbox);checkbox.checked=true;
  for(const [name,value] of Object.entries({label:'Home',line1:'12',line2:'Baker Street',city:'London',postcode:'NW1 7AA'}))view.inputs.find(x=>x.name===name).value=value;
  await view.form.onsubmit({preventDefault(){}});
  assert.equal(view.calls.length,1);
  assert.equal(view.calls[0].options.method,'POST');
  assert.equal(JSON.parse(view.calls[0].options.body).independentlyEntered,true);
  assert.equal(view.signals[0][0],'anise-postcode-directory-updated');
});
test('unverified correction stays unverified and does not signal learning',async()=>{
  const view=setup({id:'address',updatedAtUtc:'token'},false);
  await view.form.onsubmit({preventDefault(){}});
  assert.equal(view.calls[0].options.method,'PUT');
  assert.equal(JSON.parse(view.calls[0].options.body).independentlyEntered,false);
  assert.equal(view.signals.length,0);
});
