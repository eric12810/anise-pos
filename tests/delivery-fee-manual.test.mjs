import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import vm from 'node:vm';
import { fileURLToPath } from 'node:url';

const root=path.resolve(path.dirname(fileURLToPath(import.meta.url)),'..');
const pos=fs.readFileSync(path.join(root,'src/AnisePOS.Api/wwwroot/pos.html'),'utf8');
function extract(begin,end){const start=pos.indexOf(begin),stop=pos.indexOf(end,start);assert.ok(start>0&&stop>start);return pos.slice(start,stop)}

test('manual delivery charge replaces the quote without a checkbox and resets with the address',async()=>{
  assert.doesNotMatch(pos,/id="delivery-fee-override"/);
  assert.match(pos,/<button id="delivery-fee-decrease"[^>]*>◀<\/button><input id="delivery-fee"[^>]*step="0\.50"[^>]*><button id="delivery-fee-increase"[^>]*>▶<\/button>/);
  const fee={value:'0.00',addEventListener(name,handler){if(name==='input')this.onInput=handler},dispatchEvent(event){this.onInput?.({target:this,...event})}},status={textContent:''};
  const decrease={},increase={};
  const context={document:{querySelector:selector=>({'#delivery-fee':fee,'#delivery-fee-status':status,'#delivery-fee-decrease':decrease,'#delivery-fee-increase':increase}[selector])},
    fetch:async()=>({ok:true,json:async()=>({eligible:true,deliveryFee:2,requiresApproval:false})}),
    AbortSignal:{timeout:()=>undefined},Event:class{constructor(type){this.type=type}},renderCart:()=>{}};
  vm.createContext(context);
  vm.runInContext(extract('let deliveryQuote=null,','function createSuggestionPanel(')+extract("document.querySelector('#delivery-fee').addEventListener('input'",'const customFeeInput='),context);
  vm.runInContext(extract('function adjustDeliveryFee(deltaPence)',"document.querySelector('#address-select').onchange"),context);
  await context.quoteDelivery('NW1 8ET');assert.equal(fee.value,'2.00');assert.equal(status.textContent,'');
  increase.onclick();assert.equal(fee.value,'2.50');assert.equal(vm.runInContext('manualDeliveryFeeOverride',context),true);
  decrease.onclick();assert.equal(fee.value,'2.00');
  fee.value='0.00';decrease.onclick();assert.equal(fee.value,'0.00');
  fee.value='1.30';increase.onclick();assert.equal(fee.value,'1.80');
  fee.value='4.50';fee.onInput({target:fee});assert.equal(vm.runInContext('manualDeliveryFeeOverride',context),true);assert.equal(status.textContent,'');
  await context.quoteDelivery('NW1 8ET');assert.equal(fee.value,'4.50');
  fee.value='';fee.onInput({target:fee});assert.equal(vm.runInContext('manualDeliveryFeeOverride',context),false);
  assert.match(status.textContent,/valid delivery charge/);
  context.invalidateDeliveryQuote();assert.equal(fee.value,'0.00');assert.equal(vm.runInContext('manualDeliveryFeeOverride',context),false);
});

test('order guard requires a valid manually entered fee when the quote is unavailable',async()=>{
  const fields=Object.fromEntries(['place','notice','delivery-fee','custom-fee','custom-fee-description','delivery-address','delivery-address-2','customer-name','customer-phone','delivery-instructions','notes','estimate-minutes'].map(id=>[id,{value:'',textContent:'',className:'',disabled:false}]));
  fields['delivery-fee'].value='4.50';fields['delivery-address'].value='10 High Street';fields['custom-fee'].value='0.00';fields['estimate-minutes'].value='20';
  const requests=[];const context={state:{type:'Delivery',deliveryAddress:{postcode:'NW1 8ET'},payment:'Cash',cart:[{variantId:'v',qty:1,mods:[]}]},
    placingOrder:false,printingDraft:false,manualDeliveryFeeOverride:false,deliveryQuote:null,selectedCustomerId:null,selectedAddressId:null,addressProvenance:'TelephoneManual',independentAddressBeforeGoogle:null,
    document:{querySelector:selector=>fields[selector.slice(1)]},AbortSignal:{timeout:()=>undefined},
    fetch:async(url,options)=>{requests.push({url,options});return {ok:false,json:async()=>({message:'Synthetic rejection'})}},load:()=>{}};
  vm.createContext(context);vm.runInContext(extract("document.querySelector('#place').onclick=async()=>{",'let routeVersion=0'),context);
  await fields.place.onclick();assert.equal(requests.length,0);assert.match(fields.notice.textContent,/Enter a delivery charge manually/);
  context.manualDeliveryFeeOverride=true;fields['delivery-fee'].value='';await fields.place.onclick();assert.equal(requests.length,0);assert.match(fields.notice.textContent,/valid delivery charge/);
  fields['delivery-fee'].value='4.50';await fields.place.onclick();assert.equal(requests.length,1);
  assert.equal(JSON.parse(requests[0].options.body).deliveryFee,4.5);
});
