import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import vm from 'node:vm';
import { fileURLToPath } from 'node:url';

const root=path.resolve(path.dirname(fileURLToPath(import.meta.url)),'..');
const pos=fs.readFileSync(path.join(root,'src/AnisePOS.Api/wwwroot/pos.html'),'utf8');
const start=pos.indexOf('scheduleLocalLookup=()=>{',pos.indexOf('const localResults=')),end=pos.indexOf('scheduleRoute=()=>',start);
assert.ok(start>0&&end>start);

function setup(results){
  const manualPostcode={value:''},localStatus={textContent:''},line2={value:''},routeSummary={textContent:''};
  const panel={items:[],opens:0,render(items){this.items=items},open(){this.opens++}};
  const timers=[],requests=[],events={};
  const context={window:{addEventListener:(type,handler)=>{events[type]=handler}},manualPostcode,postcodeSearch:manualPostcode,localStatus,localSuggestions:panel,
    state:{type:'Delivery',deliveryAddress:{postcode:''}},lastLookupKey:'',lastLookupData:null,localLookupVersion:0,localLookupTimer:null,
    addressProvenance:'Unknown',selectedPlace:null,routeVersion:0,
    clearTimeout:()=>{},setTimeout:fn=>{timers.push(fn);return timers.length},AbortSignal:{timeout:()=>undefined},encodeURIComponent,
    document:{querySelector:selector=>({'#delivery-address-2':line2,'#route-summary':routeSummary}[selector])},
    invalidateDeliveryQuote:()=>{},quoteDelivery:()=>{},scheduleRoute:()=>{},saveDraft:()=>{},
    fetch:(url)=>{requests.push(url);if(url.includes('/usage'))return Promise.resolve({ok:true});const value=results[url.split('postcode=')[1]];return Promise.resolve({ok:true,json:async()=>value})}
  };
  vm.createContext(context);
  const cacheStart=pos.indexOf('clearLocalCache=()=>{',pos.indexOf('const localResults='));
  const cacheEnd=pos.indexOf('switchToManualSearch=()=>',cacheStart);
  vm.runInContext(pos.slice(cacheStart,cacheEnd),context);
  vm.runInContext(pos.slice(start,end),context);
  return {context,manualPostcode,localStatus,line2,panel,timers,requests,events};
}

test('one or several local streets appear under a complete postcode and selection keeps postcode',async()=>{
  const one={postcode:'NW1 8ET',streets:[{id:'a',streetName:'High Street'}]};
  const several={postcode:'NW1 8EU',streets:[{id:'b',streetName:'West Road'},{id:'c',streetName:'East Road'}]};
  const view=setup({NW18ET:one,NW18EU:several});view.manualPostcode.value='NW1 8ET';
  view.context.scheduleLocalLookup();await view.timers.pop()();
  assert.equal(view.panel.items.length,1);assert.equal(view.panel.opens,1);
  view.panel.items[0].onSelect();assert.equal(view.line2.value,'High Street');assert.equal(view.manualPostcode.value,'NW1 8ET');assert.equal(view.context.addressProvenance,'LocalSuggestion');
  view.manualPostcode.value='NW1 8EU';view.context.scheduleLocalLookup();await view.timers.pop()();
  assert.deepEqual(view.panel.items.map(item=>item.title),['West Road','East Road']);
  view.panel.items[1].onSelect();assert.equal(view.line2.value,'East Road');assert.equal(view.manualPostcode.value,'NW1 8EU');
});

test('no streets leaves no panel and repeated postcode uses cached data',async()=>{
  const view=setup({NW18ET:{postcode:'NW1 8ET',streets:[]}});view.manualPostcode.value='NW1 8ET';
  view.context.scheduleLocalLookup();await view.timers.pop()();assert.equal(view.panel.items.length,0);assert.equal(view.panel.opens,0);
  assert.match(view.localStatus.textContent,/No local streets/);
  view.context.scheduleLocalLookup();await view.timers.pop()();
  assert.equal(view.requests.filter(url=>url.includes('/lookup')).length,1);
});

test('invalidating after Save address lets the next lookup retrieve a newly learned street',async()=>{
  const results={NW18ET:{postcode:'NW1 8ET',streets:[]}};
  const view=setup(results);view.manualPostcode.value='NW1 8ET';
  view.context.scheduleLocalLookup();await view.timers.pop()();
  results.NW18ET={postcode:'NW1 8ET',streets:[{id:'new',streetName:'Baker Street'}]};
  view.context.clearLocalCache();
  view.context.scheduleLocalLookup();await view.timers.pop()();
  assert.equal(view.requests.filter(url=>url.includes('/lookup')).length,2);
  assert.deepEqual(view.panel.items.map(item=>item.title),['Baker Street']);
  assert.equal(view.manualPostcode.value,'NW1 8ET');
});

test('Customer Management learning invalidates an open POS postcode cache',async()=>{
  const one={postcode:'NW1 8ET',streets:[]};
  const view=setup({NW18ET:one});view.manualPostcode.value='NW1 8ET';view.context.scheduleLocalLookup();
  await view.timers.shift()();assert.equal(view.requests.filter(x=>x.includes('/lookup')).length,1);
  view.events.storage({key:'anise-postcode-directory-updated'});
  view.context.scheduleLocalLookup();await view.timers.shift()();
  assert.equal(view.requests.filter(x=>x.includes('/lookup')).length,2);
});
