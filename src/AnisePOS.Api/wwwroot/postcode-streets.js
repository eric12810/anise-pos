const message=document.querySelector('#message'),rows=document.querySelector('#rows'),stats=document.querySelector('#stats');
async function api(path,options={}){const response=await fetch('/api/postcode-streets/manage'+path,{credentials:'same-origin',cache:'no-store',...options});if(response.status===401){location.href='/staff-login.html';throw new Error('Sign in required.')}if(!response.ok){let data={};try{data=await response.json()}catch{}throw new Error(data.message||'Request failed ('+response.status+').')}return response.status===204?null:response.json()}
function element(tag,text,className){const node=document.createElement(tag);if(text!==undefined)node.textContent=text;if(className)node.className=className;return node}
function date(value){return value?new Date(value).toLocaleDateString('en-GB'):'—'}
async function load(){try{const query=document.querySelector('#query').value.trim();const [items,summary]=await Promise.all([api('?query='+encodeURIComponent(query)),api('/stats')]);rows.replaceChildren();for(const item of items){const row=element('div',undefined,'row'),heading=element('strong',item.postcode+' · '+item.streetName+(item.isSuppressed?' · Suppressed':'')),details=element('p',item.dataSource+' · First: '+date(item.firstConfirmedAtUtc)+' · Last: '+date(item.lastConfirmedAtUtc)+' · Confirmations: '+item.confirmationCount,'muted'),actions=element('div',undefined,'actions'),edit=element('button','Correct street'),toggle=element('button',item.isSuppressed?'Restore':'Suppress');edit.onclick=async()=>{const name=prompt('Correct street name',item.streetName);if(name===null||name===item.streetName)return;await change(item,{streetName:name})};toggle.onclick=async()=>{if(!confirm((item.isSuppressed?'Restore':'Suppress')+' '+item.postcode+' · '+item.streetName+'?'))return;await change(item,{isSuppressed:!item.isSuppressed})};actions.append(edit,toggle);row.append(heading,details,actions);rows.append(row)}if(!items.length)rows.append(element('p','No matching streets.','muted'));stats.replaceChildren();for(const [label,value] of [['Active postcodes',summary.activePostcodes],['Active streets',summary.activeCombinations],['New (30 days)',summary.newLast30Days],['Suppressed',summary.suppressed],['Local lookups',summary.usage.lookupRequests],['Matches',summary.usage.lookupMatches],['Local selections',summary.usage.localSelections],['Google fallback attempts',summary.usage.googleFallbacks],['Lookup match rate',(summary.usage.matchRate*100).toFixed(0)+'%'],['Indicative selection rate',(summary.usage.selectionRate*100).toFixed(0)+'%']]){const tile=element('div');tile.append(element('strong',String(value)),element('span',label));stats.append(tile)}message.textContent=''}catch(error){message.textContent=error.message}}
async function change(item,patch){try{await api('/'+item.id,{method:'PATCH',headers:{'Content-Type':'application/json'},body:JSON.stringify({...patch,updatedAtUtc:item.updatedAtUtc})});await load()}catch(error){message.textContent=error.message}}
document.querySelector('#search').onsubmit=event=>{event.preventDefault();load()};
document.querySelector('#add').onsubmit=async event=>{event.preventDefault();try{await api('',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({postcode:document.querySelector('#postcode').value,streetName:document.querySelector('#street').value})});event.target.reset();await load()}catch(error){message.textContent=error.message}};
load();

let recoveryPreview=null;
const recoverySelected=new Set();
const recoveryMessage=document.querySelector('#recovery-message');
const recoveryRows=document.querySelector('#recovery-rows');
function visibleRecoveryCandidates(){
  if(!recoveryPreview)return [];
  const status=document.querySelector('#recovery-filter').value;
  const query=document.querySelector('#recovery-search').value.trim().toLocaleLowerCase();
  return recoveryPreview.candidates.filter(item=>(status==='All'||item.status===status)&&
    (!query||(item.postcode+' '+item.streetName+' '+item.sources.join(' ')).toLocaleLowerCase().includes(query)));
}
function renderRecovery(){
  recoveryRows.replaceChildren();
  for(const item of visibleRecoveryCandidates()){
    const row=element('tr');
    const check=document.createElement('input');check.type='checkbox';check.setAttribute('aria-label','Select '+item.postcode+' '+item.streetName);
    check.disabled=item.status!=='New';check.checked=recoverySelected.has(item.key);
    check.onchange=()=>{if(check.checked)recoverySelected.add(item.key);else recoverySelected.delete(item.key);updateRecoverySelection()};
    const cell=element('td');cell.append(check);row.append(cell);
    for(const value of [item.postcode,item.streetName,item.sources.join(', '),String(item.supportingRecords),item.status])row.append(element('td',value));
    recoveryRows.append(row);
  }
  if(!recoveryRows.children.length){const row=element('tr'),cell=element('td','No candidates match this filter.');cell.colSpan=6;row.append(cell);recoveryRows.append(row)}
  updateRecoverySelection();
}
function updateRecoverySelection(){
  document.querySelector('#recovery-selection').textContent=recoverySelected.size+' selected (maximum 500 per recovery).';
  document.querySelector('#recovery-apply').disabled=recoverySelected.size===0||recoverySelected.size>500;
}
async function previewRecovery(){
  const button=document.querySelector('#recovery-preview');button.disabled=true;recoveryMessage.textContent='Examining historical records…';
  try{
    recoveryPreview=await api('/recovery-preview');recoverySelected.clear();
    const statsNode=document.querySelector('#recovery-stats');statsNode.replaceChildren();
    for(const [label,value] of [['Records examined',recoveryPreview.totalExamined],['Eligible records',recoveryPreview.eligibleRecords],['Unique combinations',recoveryPreview.uniqueCombinations],['Existing matches',recoveryPreview.existingMatches],['New combinations',recoveryPreview.newCombinations],['Suppressed excluded',recoveryPreview.suppressedCombinations],['Corrected excluded',recoveryPreview.correctedCombinations],['Unknown provenance',recoveryPreview.unknownProvenance],['Invalid or ambiguous',recoveryPreview.invalidOrAmbiguous],['Other excluded',recoveryPreview.otherExcluded]]){
      const tile=element('div');tile.append(element('strong',String(value)),element('span',label));statsNode.append(tile);
    }
    document.querySelector('#recovery-content').hidden=false;renderRecovery();recoveryMessage.textContent='Preview ready. No records were changed.';
  }catch(error){recoveryMessage.textContent=error.message}finally{button.disabled=false}
}
document.querySelector('#recovery-preview').onclick=previewRecovery;
document.querySelector('#recovery-filter').onchange=renderRecovery;
document.querySelector('#recovery-search').oninput=renderRecovery;
document.querySelector('#recovery-select-all').onclick=()=>{for(const item of visibleRecoveryCandidates())if(item.status==='New')recoverySelected.add(item.key);renderRecovery()};
document.querySelector('#recovery-deselect-all').onclick=()=>{recoverySelected.clear();renderRecovery()};
document.querySelector('#recovery-apply').onclick=async()=>{
  const items=recoveryPreview?.candidates.filter(item=>recoverySelected.has(item.key)&&item.status==='New')||[];
  if(!items.length||items.length>500)return;
  if(!confirm('Recover '+items.length+' selected postcode and street combinations? The server will check them again before insertion.'))return;
  const button=document.querySelector('#recovery-apply');button.disabled=true;recoveryMessage.textContent='Recovering selected streets…';
  try{
    const result=await api('/recover',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({candidates:items.map(item=>({postcode:item.postcode,streetName:item.streetName}))})});
    document.querySelector('#recovery-result').textContent='Inserted: '+result.inserted+' · Skipped: '+result.skipped+' · Failed: '+result.failed;
    await previewRecovery();await load();
  }catch(error){recoveryMessage.textContent=error.message}finally{updateRecoverySelection()}
};
