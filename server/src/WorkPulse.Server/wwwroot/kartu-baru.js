"use strict";
/* Kartu baru: Zona waktu server, Jam PC, Update Agent. Tambahan saja. */
(function(){
const $=id=>document.getElementById(id);
const fmtWaktu=d=>new Intl.DateTimeFormat("id-ID",{weekday:"long",day:"numeric",month:"long",year:"numeric",hour:"2-digit",minute:"2-digit",second:"2-digit",hour12:false}).format(d).replace(/\./g,":");
async function postJSON(path,body){
  const t=await window.WorkPulseCsrf.ensureToken();
  const r=await fetch(path,{method:"POST",cache:"no-store",headers:{"Content-Type":"application/json","X-CSRF-Token":t},body:JSON.stringify(body||{})});
  const data=await r.json().catch(()=>({}));
  if(!r.ok) throw new Error(data.error||data.message||("Gagal ("+r.status+")"));
  return data;
}
async function getJSON(path){const r=await fetch(path,{cache:"no-store",headers:{Accept:"application/json"}});if(!r.ok)throw new Error(r.status);return r.json();}

/* Zona waktu server (Pengaturan) */
const tzSel=$("tzSelect");
if(tzSel){
  const zones=["Asia/Jakarta","Asia/Makassar","Asia/Jayapura","Asia/Pontianak","UTC"];
  tzSel.innerHTML='<option value="">Otomatis (deteksi lokal)</option>'+zones.map(z=>`<option value="${z}">${z}</option>`).join("");
  const show=d=>{
    const zona=d.zone_id||d.timezone||d.time_zone||d.zone||d.active_timezone||"";
    const jam=d.server_time||d.serverTime||d.now||d.current_time;
    const overridden=d.is_overridden===true;
    $("tzActive").textContent=overridden&&zona?("Zona aktif: "+zona):"Zona aktif: otomatis";
    $("tzClock").textContent=jam?("Jam server: "+fmtWaktu(new Date(jam))):"";
    if(overridden&&zona&&zones.includes(zona))tzSel.value=zona;
    else if(!overridden)tzSel.value="";
  };
  getJSON("/admin/timezone").then(show).catch(()=>{$("tzMsg").textContent="Pengaturan zona waktu belum tersedia di server.";});
  $("tzSave").addEventListener("click",async()=>{
    $("tzMsg").textContent="Menyimpan…";
    try{const d=await postJSON("/admin/timezone",{zone_id:tzSel.value||null});show(d);$("tzMsg").textContent="Tersimpan.";}
    catch(e){$("tzMsg").textContent="Gagal menyimpan: "+e.message;}
  });
}

/* Update Agent (PC & Agent) */
const btnReload=$("btnReloadManifest");
if(btnReload){
  btnReload.addEventListener("click",async()=>{
    $("updateMsg").textContent="Memuat ulang…";
    try{
      const d=await postJSON("/admin/updates/reload",{});
      const v=d.offered_version||d.version||d.latest_version||d.manifest_version||"";
      $("updateOffered").textContent=v?("Versi ditawarkan: "+v):"Manifest dimuat ulang.";
      $("updateMsg").textContent="Berhasil dimuat ulang.";
    }catch(e){$("updateMsg").textContent="Gagal: "+e.message;}
  });
}

/* Selisih jam PC: badge Daftar PC + kartu Jam PC Detail */
const offsetOf=r=>typeof r.clock_offset_seconds==="number"?r.clock_offset_seconds:null;
const statusJam=s=>({ok:"Sinkron",synced:"Sinkron",corrected:"Sudah disesuaikan otomatis ke jam server",ahead:"Jam PC lebih cepat dari server",behind:"Jam PC lebih lambat dari server",unknown:"Belum diketahui"})[s]||"Belum diketahui";
const fmtSelisih=s=>{
  const a=Math.abs(Math.round(s));
  if(a<=60)return a+" detik";
  if(a<3600)return Math.round(a/60)+" menit";
  return (a/3600).toFixed(1).replace(".",",")+" jam";
};
const jamCard=$("jamPcCard");
if(jamCard||$("agentsBody")){
  getJSON("/clients/agents").then(data=>{
    const rows=Array.isArray(data)?data:(data.clients||data.agents||[]);
    if(jamCard){
      const id=new URLSearchParams(location.search).get("id");
      const row=rows.find(r=>r.client_id===id);
      const off=row?offsetOf(row):null;
      if(row){
        jamCard.hidden=false;
        const ambang=typeof row.clock_threshold_seconds==="number"?row.clock_threshold_seconds:60;
        const jamPC=row.clock_last_client_time?fmtWaktu(new Date(row.clock_last_client_time)):"Belum diketahui";
        const jamServer=row.clock_server_time?fmtWaktu(new Date(row.clock_server_time)):"Belum diketahui";
        $("jamPcBody").innerHTML=
          `<tr><td>Jam PC</td><td class="num">${jamPC}</td></tr>`+
          `<tr><td>Jam server</td><td class="num">${jamServer}</td></tr>`+
          `<tr><td>Selisih jam PC</td><td class="num">${off===null?"Belum diketahui":fmtSelisih(off)+(off>0?" lebih cepat":off<0?" lebih lambat":"")}</td></tr>`+
          `<tr><td>Ambang penyesuaian</td><td class="num">${fmtSelisih(ambang)}</td></tr>`+
          `<tr><td>Status sinkron</td><td class="num">${statusJam(row.clock_sync_status)}</td></tr>`;
      }
    }
    /* Badge di Daftar PC: tempel ke sel nama PC yang cocok */
    const body=$("agentsBody");
    if(body){
      const apply=()=>{
        rows.forEach(r=>{
          const off=offsetOf(r);if(off===null)return;
          if(!r.clock_exceeds_threshold)return;
          body.querySelectorAll("tr").forEach(tr=>{
            if(tr.dataset.jamBadge||!tr.textContent.includes(r.hostname||r.client_id))return;
            tr.dataset.jamBadge="1";
            const b=document.createElement("span");b.className="badge-jam";
            b.textContent="Jam selisih "+fmtSelisih(off);
            (tr.querySelector("td")||tr).appendChild(b);
          });
        });
      };
      apply();new MutationObserver(apply).observe(body,{childList:true});
    }
  }).catch(()=>{});
}
})();
