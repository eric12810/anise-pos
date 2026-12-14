import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import vm from 'node:vm';
import {fileURLToPath} from 'node:url';

const root=path.resolve(path.dirname(fileURLToPath(import.meta.url)),'..');
const pos=fs.readFileSync(path.join(root,'src/AnisePOS.Api/wwwroot/pos.html'),'utf8');
const start=pos.indexOf('const draftFields=');
const end=pos.indexOf('async function load(){',start);
assert.ok(start>0&&end>start);
const source=pos.slice(start,end);
const ids=['customer-name','customer-phone','manual-postcode','delivery-address','delivery-address-2','delivery-instructions','delivery-fee','custom-fee','custom-fee-description','notes','estimate-minutes','delivery-fields','notice'];

function page(storage){
  const elements=Object.fromEntries(ids.map(id=>[id,{value:'',hidden:false,textContent:'',addEventListener(){}}]));
  elements['estimate-minutes'].value='10';
  const typeButtons=['Collection','Delivery'].map(type=>({dataset:{type},classList:{toggle(_,active){this.active=active}}}));
  const cart={addEventListener(){}};
  const state={menu:[{products:[{name:'Tofu',variants:[{id:'variant-1',name:'Regular',price:9}],modifierGroups:[{modifiers:[{id:'mod-1',name:'Chilli',priceAdjustment:1}]}]}]}],cart:[],type:'Collection',payment:'Cash',deliveryAddress:{postcode:'',line1:'',line2:''}};
  const calls={render:0,quote:[],savedAddresses:0};
  const context={state,postcodeSearch:elements['manual-postcode'],manualDeliveryFeeOverride:false,addressProvenance:'Unknown',addressSourceLocked:false,independentAddressBeforeGoogle:null,selectedCustomerId:null,selectedCustomerName:'',selectedAddressId:null,savedAddresses:[],
    document:{getElementById:id=>elements[id],querySelector:selector=>selector==='.cart'?cart:elements[selector.slice(1)],querySelectorAll:()=>typeButtons},
    localStorage:{setItem:(key,value)=>storage.set(key,value),getItem:key=>storage.get(key)||null,removeItem:key=>storage.delete(key)},
    updateEstimateOptions:()=>{elements['estimate-minutes'].value=state.type==='Delivery'?'30':'10'},
    selectPayment:method=>{state.payment=method},renderCart:()=>calls.render++,renderSavedAddresses:()=>calls.savedAddresses++,quoteDelivery:postcode=>calls.quote.push(postcode),
    cartLineKey:(variantId,mods,instructions)=>`${variantId}|${mods.map(mod=>mod.id).join(',')}|${instructions}`};
  vm.createContext(context);vm.runInContext(source,context);vm.runInContext("draftStorageKey='anise.pos.draft.v1.staff-1'",context);
  return {context,elements,state,calls};
}

test('new order details and dishes survive a page reload for the same staff member',()=>{
  const storage=new Map();
  const first=page(storage);
  first.state.type='Delivery';first.state.payment='Stripe';first.state.deliveryAddress={postcode:'AB1 2CD',line1:'1 High Street',line2:'Flat 2'};
  first.state.cart=[{variantId:'variant-1',mods:[{id:'mod-1',name:'Chilli',price:1}],instructions:'No onion',qty:2}];
  Object.assign(first.elements['customer-name'],{value:'Test Customer'});
  Object.assign(first.elements['customer-phone'],{value:'07123456789'});
  Object.assign(first.elements['manual-postcode'],{value:'AB1 2CD'});
  Object.assign(first.elements['delivery-address'],{value:'1 High Street'});
  Object.assign(first.elements['delivery-address-2'],{value:'Flat 2'});
  Object.assign(first.elements['delivery-fee'],{value:'3.50'});
  Object.assign(first.elements['notes'],{value:'Ring bell'});
  first.elements['estimate-minutes'].value='45';
  first.context.manualDeliveryFeeOverride=true;
  first.context.saveDraft();

  const second=page(storage);
  second.context.restoreDraft();
  assert.equal(second.state.type,'Delivery');
  assert.equal(second.state.payment,'Stripe');
  assert.equal(second.state.cart[0].qty,2);
  assert.equal(second.state.cart[0].unit,9);
  assert.equal(second.state.cart[0].instructions,'No onion');
  assert.equal(second.elements['customer-name'].value,'Test Customer');
  assert.equal(second.elements['delivery-fee'].value,'3.50');
  assert.equal(second.elements['notes'].value,'Ring bell');
  assert.equal(second.elements['estimate-minutes'].value,'45');
  assert.equal(second.context.manualDeliveryFeeOverride,true);
  assert.deepEqual(second.calls.quote,['AB1 2CD']);
  assert.equal(storage.size,1);
  second.context.clearSavedDraft();
  assert.equal(storage.size,0);
});

test('printing a draft has no storage cleanup path',()=>{
  const handler=pos.slice(pos.indexOf("document.querySelector('#print-draft').onclick"),pos.indexOf('async function autoPrintReceipt'));
  assert.doesNotMatch(handler,/clearSavedDraft/);
  const place=pos.slice(pos.indexOf("document.querySelector('#place').onclick"),pos.indexOf('let routeVersion=',pos.indexOf("document.querySelector('#place').onclick")));
  assert.match(place,/clearSavedDraft\(\)/);
});
