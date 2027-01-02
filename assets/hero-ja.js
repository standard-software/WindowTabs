/* Each display mode remembers its own selected photograph. */
(() => {
 const gallery=document.querySelector('.hero-gallery'); if(!gallery)return;
 const buttons=[...gallery.querySelectorAll('[data-hero-theme]')];
 const remembered={light:'daylight',dark:'deep-ocean'};
 const mode=()=>document.documentElement.dataset.theme==='dark'?'dark':'light';
 function select(button){
  const key=button.dataset.heroTheme; remembered[mode()]=key;
  const url=gallery.querySelector('.image-link').getAttribute('href').replace(/h5-hero-.*$/,'h5-hero-')+key;
  gallery.querySelectorAll('source').forEach(s=>{s.srcset=url+(s.media.includes('1250')?'-medium':'-mobile')+'.png';});
  const img=gallery.querySelector('img'); img.src=gallery.querySelector('.image-link').href=url+'.png';
  img.alt=button.textContent.trim()+' / '+gallery.querySelector('[data-alt]').dataset.alt;
  buttons.forEach(b=>b.setAttribute('aria-pressed',String(b===button)));
 }
 function refresh(){buttons.forEach(b=>{b.hidden=b.dataset.heroMode!==mode();b.disabled=false;});select(buttons.find(b=>b.dataset.heroTheme===remembered[mode()]));}
 buttons.forEach(b=>{
  b.addEventListener('click',()=>select(b));
  b.addEventListener('keydown',e=>{
   const visible=buttons.filter(b=>!b.hidden),i=visible.indexOf(b),offset={ArrowRight:1,ArrowDown:3,ArrowLeft:-1,ArrowUp:-3}[e.key];
   if(!offset&&!['Home','End'].includes(e.key))return;e.preventDefault();
   const next=visible[e.key==='Home'?0:e.key==='End'?5:(i+offset+6)%6];next.focus();select(next);
  });
 });
 window.addEventListener('shot-theme-change',refresh);
 new MutationObserver(refresh).observe(document.documentElement,{attributes:true,attributeFilter:['data-theme']});
 refresh();
})();
/* Use recording metadata when replacement clips have different dimensions. */
document.querySelectorAll('.cinema video').forEach(video => {
 const size = () => {
  if (!video.videoWidth) return;
  video.width = video.videoWidth; video.height = video.videoHeight;
  const clip = video.closest('.clip');
  if (clip) clip.style.setProperty('--clip-width', video.videoWidth + 'px');
 };
 video.addEventListener('loadedmetadata', size); size();
});
