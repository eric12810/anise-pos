import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import vm from 'node:vm';
import { fileURLToPath } from 'node:url';

const root=path.resolve(path.dirname(fileURLToPath(import.meta.url)),'..');
const pos=fs.readFileSync(path.join(root,'src/AnisePOS.Api/wwwroot/pos.html'),'utf8');
const start=pos.indexOf('function createSuggestionPanel('),end=pos.indexOf('let phoneLookupTimer',start);
assert.ok(start>0&&end>start);

class Element {
  constructor(tag='div') { this.tag=tag; this.hidden=false; this.children=[]; this.listeners={}; this.attrs={}; this.style={}; }
  addEventListener(name,fn) { (this.listeners[name]??=[]).push(fn); }
  dispatch(name,event={}) { for(const fn of this.listeners[name]??[])fn({target:this,preventDefault(){},...event}); }
  append(...children) { this.children.push(...children); }
  replaceChildren(...children) { this.children=children; }
  get childElementCount() { return this.children.length; }
  setAttribute(name,value) { this.attrs[name]=value; }
  contains(target) { return target===this||this.children.some(child=>child.contains(target)); }
  querySelector(selector) { return this.querySelectorAll(selector)[0]; }
  querySelectorAll(selector) { return selector==='button'?this.children.filter(child=>child.tag==='button'):[]; }
  getBoundingClientRect() { return {left:500,top:100,bottom:144,width:240}; }
  focus() { this.owner.activeElement=this; this.owner.dispatch('focusin',{target:this}); }
}

function setup() {
  const document=new Element('document'),body=new Element('body');document.body=body;document.createElement=tag=>{const element=new Element(tag);element.owner=document;return element};
  const input=document.createElement('input'),panel=document.createElement('div'),toggle=document.createElement('button');panel.hidden=true;
  const window={innerWidth:1024,innerHeight:768,addEventListener(){},visualViewport:null};
  const context={document,window};vm.createContext(context);vm.runInContext(pos.slice(start,end),context);
  return {document,input,panel,toggle,create:allowed=>context.createSuggestionPanel(input,panel,toggle,allowed)};
}

test('floating suggestions open, select, reopen and dismiss without changing the input',()=>{
  const {document,input,panel,toggle,create}=setup();const selected=[];input.value='07123456789';
  const suggestions=create(()=>true);
  suggestions.render([{title:'Flat 3, High Street',detail:'NW1 8ET · Last used',selected:true,onSelect:()=>selected.push('first')},{title:'+ New delivery address',newAddress:true,onSelect:()=>selected.push('new')}]);
  input.dispatch('focus');assert.equal(panel.hidden,false);assert.equal(input.attrs['aria-expanded'],'true');
  assert.equal(panel.children[0].attrs['aria-selected'],'true');assert.equal(panel.children[0].children[1].textContent,'NW1 8ET · Last used');
  panel.children[1].dispatch('click');assert.deepEqual(selected,['new']);assert.equal(panel.hidden,true);assert.equal(input.value,'07123456789');
  toggle.dispatch('click');assert.equal(panel.hidden,false);
  document.dispatch('pointerdown',{target:document.body});assert.equal(panel.hidden,true);
  input.dispatch('click');assert.equal(panel.hidden,false);
  input.dispatch('keydown',{key:'Escape'});assert.equal(panel.hidden,true);
});

test('empty and collection-order suggestions never open',()=>{
  const {input,panel,create}=setup();let delivery=true;const suggestions=create(()=>delivery);
  input.dispatch('click');assert.equal(panel.hidden,true);
  suggestions.render([{title:'High Street',onSelect:()=>{}}]);delivery=false;input.dispatch('click');assert.equal(panel.hidden,true);
  delivery=true;input.dispatch('click');assert.equal(panel.hidden,false);
  suggestions.render([]);assert.equal(panel.hidden,true);
});

test('saved address options identify the last used address and retain the new-address action',()=>{
  const begin=pos.indexOf('function renderSavedAddresses(){'),finish=pos.indexOf('function clearSavedSelection()',begin);
  const toggle={hidden:true},panels=[],context={state:{type:'Delivery'},selectedAddressId:'other',
    savedAddressToggle:toggle,savedSuggestions:{render:items=>panels.push(items)},applySavedAddress:()=>{},
    savedAddresses:[
      {addressId:'recent',line1:'Flat 3',line2:'High Street',postcode:'NW1 8ET',lastUsedAtUtc:'2026-11-30T12:00:00Z'},
      {addressId:'other',line1:'12',line2:'West Road',postcode:'NW1 8EU'}
    ]};
  vm.createContext(context);vm.runInContext(pos.slice(begin,finish),context);context.renderSavedAddresses();
  assert.equal(toggle.hidden,false);assert.deepEqual(panels[0].map(item=>item.title),['Flat 3, High Street','12, West Road','+ New delivery address']);
  assert.match(panels[0][0].detail,/Last used/);assert.equal(panels[0][1].selected,true);
  context.state.type='Collection';context.renderSavedAddresses();assert.equal(toggle.hidden,true);
});
