(() => {
  'use strict';
  const root = document.documentElement;
  const theme = document.getElementById('theme');
  const osTheme = matchMedia('(prefers-color-scheme: dark)');
  const applyTheme = preference => {
    root.dataset.preference = preference;
    root.dataset.theme = preference === 'system' ? (osTheme.matches ? 'dark' : 'light') : preference;
    window.updateThemeShots();
  };
  if (theme) {
    theme.value = root.dataset.preference || 'system';
    theme.addEventListener('change', () => {
      applyTheme(theme.value);
      try { localStorage.setItem('wt-theme', theme.value); } catch (_) {}
      const url = new URL(location.href); url.searchParams.delete('theme'); history.replaceState(null, '', url);
    });
    osTheme.addEventListener('change', () => { if (theme.value === 'system') applyTheme('system'); });
  }
  document.querySelectorAll('[data-language]').forEach(link => link.addEventListener('click', () => {
    try { localStorage.setItem('wt-language', link.dataset.language); } catch (_) {}
    if (location.hash && link.pathname.endsWith('guide.html')) link.hash = location.hash;
  }));
  document.querySelectorAll('.languages').forEach(menu => {
    document.addEventListener('click', e => { if (!menu.contains(e.target)) menu.open = false; });
    menu.addEventListener('keydown', e => { if (e.key === 'Escape') { menu.open = false; menu.querySelector('summary').focus(); } });
  });
  const videos = document.querySelectorAll('video');
  const loadVideo = video => {
    const source = video.querySelector('source[data-src]');
    if (source) { source.src = source.dataset.src; source.removeAttribute('data-src'); video.load(); }
  };
  if ('IntersectionObserver' in window) {
    const observer = new IntersectionObserver(entries => entries.forEach(entry => { if (entry.isIntersecting) { loadVideo(entry.target); observer.unobserve(entry.target); } }), {rootMargin:'200px'});
    videos.forEach(v => observer.observe(v));
  } else videos.forEach(loadVideo);
  document.querySelectorAll('[data-snap-widget="feature"]').forEach(widget=>{
    window.setupSnapWidget(widget);
    widget.addEventListener('snapcommit',e=>{widget.closest('.snap-lab').querySelector('.lab-result-text').textContent=e.detail.text;});
  });
  document.querySelectorAll('[data-comparison]').forEach(box=>{
    const images=[...box.querySelectorAll('img')],a=images[0],b=images[1];
    if(a.getAttribute('width')!==b.getAttribute('width')||a.getAttribute('height')!==b.getAttribute('height')){box.classList.add('comparison-pair');return;}
    box.style.maxWidth=a.getAttribute('width')+'px';
    box.querySelector('.compare-images').style.aspectRatio=a.getAttribute('width')+'/'+a.getAttribute('height');
    const control=box.querySelector('.compare-control');control.hidden=false;box.classList.add('comparison-ready');
    box.style.setProperty('--reveal',control.querySelector('input').value+'%');
    control.querySelector('input').addEventListener('input',e=>box.style.setProperty('--reveal',e.target.value+'%'));
  });
  document.querySelectorAll('[data-close-example]').forEach(box=>{
    const list=box.querySelector('.close-list'),initial=list.innerHTML,popover=box.querySelector('.close-popover'),toggle=box.querySelector('[data-close-toggle]');
    const confirm=box.querySelector('[data-confirm-close]'),feedback=box.querySelector('.close-feedback');
    const update=()=>{const inputs=[...list.querySelectorAll('input')],count=inputs.filter(i=>i.checked).length;box.querySelector('[data-close-message]').textContent=(count===inputs.length?box.dataset.closeAllMessage:box.dataset.closeMessage).replace('{0}',count);box.querySelector('[data-select-all]').checked=inputs.length>0&&count===inputs.length;confirm.disabled=!count;box.querySelector('.mini-toolbar>span').textContent=[...list.querySelectorAll('input')].map(i=>i.value).join('  ');};
    list.addEventListener('change',update);
    box.querySelector('[data-select-all]').addEventListener('change',e=>{list.querySelectorAll('input').forEach(i=>i.checked=e.target.checked);update();});
    box.querySelector('[data-selected-only]').addEventListener('click',()=>{list.querySelectorAll('input').forEach(i=>i.checked=['Notes','Browser'].includes(i.value));update();});
    box.querySelector('[data-cancel-close]').addEventListener('click',()=>{popover.hidden=true;toggle.setAttribute('aria-expanded','false');toggle.focus();});
    update();
    toggle.addEventListener('click',()=>{popover.hidden=!popover.hidden;toggle.setAttribute('aria-expanded',String(!popover.hidden));});
    box.querySelector('[data-add]').addEventListener('click',()=>{
      if(!list.querySelector('input[value="Browser 2"]')){const label=document.createElement('label'),check=document.createElement('input');check.type='checkbox';check.value='Browser 2';label.append(check,document.createTextNode('Browser 2'));list.append(label);}
      popover.hidden=false;toggle.setAttribute('aria-expanded','true');update();
    });
    confirm.addEventListener('click',()=>{const names=[...list.querySelectorAll('input:checked')].map(c=>c.value);list.querySelectorAll('input:checked').forEach(c=>c.closest('label').remove());feedback.textContent=confirm.textContent+': '+names.join(', ');update();});
    box.querySelector('[data-close-reset]').addEventListener('click',()=>{list.innerHTML=initial;list.querySelectorAll('input').forEach(i=>i.disabled=false);popover.hidden=false;toggle.setAttribute('aria-expanded','true');update();});
  });
  document.querySelectorAll('[data-virtual]').forEach(box=>box.querySelectorAll('[data-desktop]').forEach(button=>button.addEventListener('click',()=>{
    box.querySelectorAll('[data-desktop]').forEach(b=>{const selected=b.dataset.desktop===button.dataset.desktop;b.setAttribute('aria-pressed',String(selected));b.classList.toggle('other-desktop',!selected);});
    box.querySelector('.virtual-window>span').textContent=button.dataset.desktop==='1'?'Notes':'Browser';
  })));
  document.querySelectorAll('[data-workspace]').forEach(box=>{
    box.querySelector('[data-rearrange]').addEventListener('click',()=>box.classList.add('rearranged'));
    box.querySelector('[data-restore]').addEventListener('click',()=>box.classList.remove('rearranged'));
  });
  document.querySelectorAll('[data-theme-studio]').forEach(box=>box.querySelectorAll('[data-sample-theme]').forEach(button=>button.addEventListener('click',()=>{
    box.querySelector('.theme-samples').dataset.sample=button.dataset.sampleTheme;
    box.querySelectorAll('button').forEach(b=>b.setAttribute('aria-pressed',String(b===button)));
  })));
  document.querySelectorAll('[data-group-transfer]').forEach(box=>{
    const groups=[...box.querySelectorAll(':scope>div')],tab=groups[0].querySelector('span');
    box.querySelector('[data-transfer]').addEventListener('click',()=>{(tab.parentElement===groups[0]?groups[1]:groups[0]).append(tab);});
  });
  document.querySelectorAll('[data-step-snap]').forEach(box=>{
    let monitor=0,side=-1;const screens=[...box.querySelectorAll('.step-monitors i')],sample=screens[0].firstElementChild;
    box.querySelectorAll('[data-step]').forEach(button=>button.addEventListener('click',()=>{
      const direction=Number(button.dataset.step);
      if(side===direction)monitor=(monitor+direction+3)%3;
      side=direction;screens[monitor].append(sample);sample.style.left=side===1?'50%':'0';
      box.querySelector('.step-label').textContent=(monitor+1)+' / 3';
    }));
  });
  const reducedMotion=matchMedia('(prefers-reduced-motion: reduce)');
  const contents=document.querySelector('.guide-contents');
  if(contents){
    const compact=matchMedia('(max-width: 760px)');
    const chapters=[...document.querySelectorAll('.chapter')];
    const links=[...contents.querySelectorAll('nav a')];
    const progress=contents.querySelector('.guide-progress');
    const resize=()=>{contents.open=!compact.matches;};
    resize();compact.addEventListener('change',resize);
    let pending=false;
    const update=()=>{
      pending=false;
      const threshold=compact.matches?160:120;
      let current=chapters[0];
      for(const chapter of chapters){if(chapter.getBoundingClientRect().top<=threshold)current=chapter;}
      links.forEach(link=>{
        if(link.hash==='#'+current.id)link.setAttribute('aria-current','location');
        else link.removeAttribute('aria-current');
      });
      progress.textContent=String(chapters.indexOf(current)+1).padStart(2,'0')+' / '+chapters.length;
    };
    const schedule=()=>{if(!pending){pending=true;requestAnimationFrame(update);}};
    addEventListener('scroll',schedule,{passive:true});
    addEventListener('resize',schedule);addEventListener('hashchange',schedule);
    // Image loading and expanded settings can change chapter positions.
    if('ResizeObserver' in window)new ResizeObserver(schedule).observe(document.querySelector('.guide-layout article'));
    links.forEach(link=>link.addEventListener('click',e=>{
      if(e.button!==0||e.metaKey||e.ctrlKey||e.shiftKey||e.altKey)return;
      if(compact.matches)contents.open=false;
      const target=document.getElementById(link.hash.slice(1));
      requestAnimationFrame(()=>{
        target.scrollIntoView({block:'start',behavior:reducedMotion.matches?'instant':'smooth'});
        target.querySelector('h2').focus({preventScroll:true});
      });
    }));
    contents.addEventListener('keydown',e=>{
      if(e.key==='Escape'&&compact.matches){contents.open=false;contents.querySelector('summary').focus();}
    });
    document.querySelector('.main-nav a[href="guide.html"]').setAttribute('aria-current','page');
    update();
  }
  if('IntersectionObserver' in window){
    const reveal=new IntersectionObserver(entries=>entries.forEach(entry=>{
      if(!entry.isIntersecting)return;
      if(!reducedMotion.matches)entry.target.animate([{opacity:.65,transform:'translateY(12px)'},{opacity:1,transform:'none'}],{duration:450,easing:'ease-out'});
      reveal.unobserve(entry.target);
    }),{threshold:.12});
    document.querySelectorAll('.product-section>.feature-copy,.visual-split>.feature-copy').forEach(el=>reveal.observe(el));
    reducedMotion.addEventListener('change',()=>{if(reducedMotion.matches)document.getAnimations().forEach(animation=>animation.finish());});
  }
  // Original-image links also work without scripts. The modal retains native pixels.
  const viewer=document.createElement('dialog');viewer.className='image-viewer';viewer.setAttribute('aria-label',document.body.dataset.zoom);
  const close=document.createElement('button');close.type='button';close.textContent='× '+document.body.dataset.closeImage;close.setAttribute('aria-label',document.body.dataset.closeImage);
  const viewport=document.createElement('div');viewport.className='image-viewport';
  const enlarged=document.createElement('img');enlarged.alt='';viewport.append(enlarged);viewer.append(close,viewport);document.body.append(viewer);
  let imageOpener;
  window.addEventListener('shot-theme-change',()=>{
    if(viewer.open && imageOpener) enlarged.src=imageOpener.href;
  });
  close.addEventListener('click',()=>viewer.close());
  viewer.addEventListener('close',()=>{if(imageOpener)imageOpener.focus();});
  viewer.addEventListener('click',e=>{if(e.target===viewer)viewer.close();});
  document.querySelectorAll('.image-link').forEach(link=>link.addEventListener('click',e=>{
    e.preventDefault();imageOpener=link;const source=link.querySelector('img');enlarged.src=link.href;enlarged.alt=source.alt;
    enlarged.width=Number(source.getAttribute('width'));enlarged.height=Number(source.getAttribute('height'));
    viewer.showModal();viewport.scrollTop=0;viewport.scrollLeft=0;close.focus();
  }));
  const enable=scope=>scope.querySelectorAll('[data-enable]').forEach(el=>{el.disabled=false;el.removeAttribute('data-enable');});
  const demo = document.getElementById('demo');
  // General components have all finished initializing at this point.
  document.querySelectorAll('[data-enable]').forEach(el=>{if(!el.closest('.demo-section')){el.disabled=false;el.removeAttribute('data-enable');}});


  if (!demo) return;
  demo.querySelector('.demo-controls').hidden = false;
  const scene = demo.querySelector('.desktop-scene');
  const group = document.getElementById('sample-window');
  const detached = demo.querySelector('.detached-window');
  const panel = document.getElementById('snap-panel');
  const trigger = demo.querySelector('[data-action=snap]');
  const play = document.getElementById('play'); play.hidden = false;
  const status = document.getElementById('demo-status');
  const tabs = [...demo.querySelectorAll('[data-tab]')];
  const motion = matchMedia('(prefers-reduced-motion: reduce)');
  let active = 'Notes', split = false, edge = 0, mode = 0, timer = null, step = 0, returnFocus;
  const edges = ['top','left','bottom','right'];
  const say = key => { status.textContent = demo.dataset[key]; };
  function select(name) {
    if (name === 'Terminal' && split) name = 'Notes';
    active = name;
    if (typeof preview !== 'undefined') preview.hidden=true;
    tabs.forEach(tab => { const chosen = tab.dataset.tab === name; tab.classList.toggle('active',chosen); tab.setAttribute('aria-pressed',String(chosen)); });
    demo.querySelectorAll('[data-content]').forEach(content => { content.hidden = content.dataset.content !== name; });
    document.getElementById('app-title').textContent = name;
  }
  const preview=group.querySelector('.tab-hover-preview');
  function showPreview(name='Browser'){preview.querySelector('strong').textContent=name;preview.hidden=false;}
  tabs.forEach(tab=>{
    const show=()=>showPreview(tab.dataset.tab);
    tab.addEventListener('pointerenter',show);tab.addEventListener('focus',show);tab.addEventListener('pointerleave',()=>preview.hidden=true);tab.addEventListener('blur',()=>preview.hidden=true);
  });
  tabs.forEach(tab => tab.addEventListener('click', () => { stop(); select(tab.dataset.tab); }));
  function join() { split = false; detached.hidden = true; tabs[2].hidden = false; say('statusjoined'); }
  function detach() { split = true; detached.hidden = false; tabs[2].hidden = true; if (active === 'Terminal') select('Notes'); say('statusdetached'); }
  function changeEdge() { edge = (edge+1)%4; group.dataset.edge = edges[edge]; say('statusedges'); }
  function closePanel(restore = true) {
    const wasOpen = !panel.hidden;
    panel.hidden = true; trigger.setAttribute('aria-expanded','false');
    [...scene.children].filter(el => el !== panel).forEach(el => { el.inert = false; });
    if (restore && wasOpen && returnFocus) returnFocus.focus();
  }
  function openPanel() {
    if (!panel.hidden) { closePanel(); return; }
    returnFocus = trigger;
    mode = 0; renderMaps(); panel.hidden = false; trigger.setAttribute('aria-expanded','true');
    [...scene.children].filter(el => el !== panel).forEach(el => { el.inert = true; });
    panel.querySelector('[data-mode]').focus();
  }
  function applyDestination({result,total}) {
    group.style.cssText=`left:${2+result.x/total.w*96}%;top:${10+result.y/total.h*76}%;width:${result.w/total.w*96}%;height:${result.h/total.h*76}%;`;
    closePanel();say('statussnap');
  }
  let backgroundLayout=-1;
  panel.querySelector('.snap-widget').addEventListener('layoutchange',e=>{
    const {screens,w,h,layoutIndex}=e.detail;
    scene.querySelectorAll('.display-label,.display-divider,.hero-display').forEach(el=>el.remove());
    screens.forEach((screen,i)=>{
      const display=document.createElement('div');display.className='hero-display';display.dataset.monitor=i;
      display.style.cssText=`left:${2+screen.x/w*96}%;top:${10+screen.y/h*76}%;width:${screen.w/w*96}%;height:${screen.h/h*76}%;`;
      const label=document.createElement('span');label.textContent=demo.dataset.monitor+' '+(i+1);display.append(label);scene.insertBefore(display,group);
    });
    if(backgroundLayout!==layoutIndex){
      backgroundLayout=layoutIndex;
      if(layoutIndex!==0){const screen=screens[0];group.style.cssText=`left:${2+screen.x/w*96}%;top:${10+screen.y/h*76}%;width:${screen.w/w*96}%;height:${screen.h/h*76}%;`;}
      else group.removeAttribute('style');
    }
  });
  const snapController = window.setupSnapWidget(panel.querySelector('.snap-widget'),applyDestination,total=>{
    // Use the actual sample rectangle even before its first placement or after
    // a viewport resize. These are the inverse of applyDestination's map scale.
    const width=group.style.width?parseFloat(group.style.width):group.getBoundingClientRect().width/scene.clientWidth*100;
    const height=group.style.height?parseFloat(group.style.height):group.getBoundingClientRect().height/scene.clientHeight*100;
    return {w:width/96*total.w,h:height/76*total.h};
  });
  function renderMaps(){snapController.reset();}
  function place(monitor,index){snapController.place(monitor,index,50);}
  panel.addEventListener('keydown',event=>{
    if(event.key==='Escape'){event.preventDefault();closePanel();return;}
    if(event.key==='Tab'){
      const focusable=[...panel.querySelectorAll('button')];const first=focusable[0],last=focusable.at(-1);
      if(event.shiftKey && document.activeElement===first){event.preventDefault();last.focus();}
      else if(!event.shiftKey && document.activeElement===last){event.preventDefault();first.focus();}
    }
  });
  document.addEventListener('keydown',e=>{if(e.key==='Escape'&&!panel.hidden){e.preventDefault();closePanel();}});
  document.addEventListener('pointerdown',e=>{if(!panel.hidden&&!panel.contains(e.target)&&e.target!==trigger)closePanel();});
  function reset(){closePanel(false);snapController.reset(true);group.removeAttribute('style');edge=0;group.dataset.edge='top';join();select('Notes');showPreview();}
  demo.querySelectorAll('[data-action]').forEach(button=>button.addEventListener('click',()=>{
    stop();const action=button.dataset.action;
    if(action==='join')join();if(action==='detach')detach();if(action==='edges')changeEdge();if(action==='snap')openPanel();if(action==='reset')reset();if(action==='cancel')closePanel();
  }));
  let introTimers=[],dragAnimation,pointer;
  function stop(){
    introTimers.forEach(clearTimeout);introTimers=[];timer=null;
    if(dragAnimation){dragAnimation.cancel();dragAnimation=null;}
    if(pointer){pointer.remove();pointer=null;}
    group.classList.remove('join-flash');
    play.textContent='▷ '+demo.dataset.play;play.setAttribute('aria-pressed','false');
    if(demo.dataset.intro!=='complete')demo.dataset.intro='stopped';
  }
  function pointTo(element){
    if(!pointer){pointer=document.createElement('i');pointer.className='demo-pointer';pointer.setAttribute('aria-hidden','true');scene.append(pointer);}
    const a=element.getBoundingClientRect(),b=scene.getBoundingClientRect();
    pointer.style.left=(a.left-b.left+a.width*.6)+'px';pointer.style.top=(a.top-b.top+12)+'px';
  }
  function start(){
    stop();reset();
    if(motion.matches){select('Browser');showPreview('Notes');demo.dataset.intro='complete';return;}
    detach();preview.hidden=true;timer=true;demo.dataset.intro='ready';
    play.textContent='Ⅱ '+demo.dataset.pause;play.setAttribute('aria-pressed','true');
    const at=(ms,fn)=>introTimers.push(setTimeout(fn,ms));
    at(500,()=>{
      demo.dataset.intro='joining';pointTo(detached.querySelector('.detached-tab'));
      const a=detached.getBoundingClientRect(),b=group.getBoundingClientRect();
      const x=b.left+b.width*.65-a.left,y=b.top-a.top;
      dragAnimation=detached.animate([{transform:'translate(0,0)'},{transform:`translate(${x}px,${y}px)`}],{duration:1250,easing:'cubic-bezier(.2,.7,.2,1)',fill:'forwards'});
      pointer.animate([{transform:'translate(0,0)'},{transform:`translate(${x}px,${y}px)`}],{duration:1250,easing:'cubic-bezier(.2,.7,.2,1)',fill:'forwards'});
    });
    at(1800,()=>{join();dragAnimation.cancel();dragAnimation=null;pointer.remove();pointer=null;group.classList.add('join-flash');demo.dataset.intro='joined';});
    at(2100,()=>group.classList.remove('join-flash'));
    at(2900,()=>{pointTo(tabs[1]);select('Browser');demo.dataset.intro='switched';});
    at(3900,()=>{pointTo(tabs[0]);showPreview('Notes');demo.dataset.intro='preview';});
    at(5000,()=>{demo.dataset.intro='complete';stop();});
  }
  play.addEventListener('click',()=>{if(timer)stop();else start();});
  demo.addEventListener('pointerdown',stop,{capture:true});
  demo.addEventListener('pointermove',stop);
  demo.addEventListener('focusin',stop);
  demo.addEventListener('keydown',stop,{capture:true});
  motion.addEventListener('change',()=>{if(motion.matches){stop();reset();select('Browser');showPreview('Notes');demo.dataset.intro='complete';}});
  document.addEventListener('visibilitychange',()=>{if(document.hidden)stop();});
  const closing=document.querySelector('.closing-window');
  if(closing){
    const copy=group.cloneNode(true);
    copy.removeAttribute('id');copy.removeAttribute('style');
    copy.querySelectorAll('[id]').forEach(el=>el.removeAttribute('id'));
    copy.querySelector('.tab-hover-preview').remove();
    copy.querySelectorAll('button').forEach(button=>{const span=document.createElement('span');span.className=button.className;span.dataset.tab=button.dataset.tab;span.innerHTML=button.innerHTML;button.replaceWith(span);});
    closing.append(copy);
    const finish=()=>{
      copy.querySelectorAll('[data-tab]').forEach(tab=>tab.classList.toggle('active',tab.dataset.tab==='Browser'));
      copy.querySelectorAll('[data-content]').forEach(content=>content.hidden=content.dataset.content!=='Browser');
      copy.querySelector('.window-caption>span').textContent='Browser';
      closing.dataset.played='true';
    };
    if(motion.matches)finish();
    else{
      let closingTimer;
      const observer=new IntersectionObserver(entries=>{if(entries.some(e=>e.isIntersecting)){observer.disconnect();closingTimer=setTimeout(finish,450);}},{threshold:.5});
      observer.observe(closing);
      motion.addEventListener('change',()=>{if(motion.matches){clearTimeout(closingTimer);observer.disconnect();finish();}});
    }
  }
  const stages=document.querySelectorAll('.snap-feature>.feature-copy,.edge-band .feature-copy,.appearance-feature>.visual-split');
  const entrance=new IntersectionObserver(entries=>entries.forEach(entry=>{if(entry.isIntersecting){if(!motion.matches)entry.target.classList.add('stage-enter');entrance.unobserve(entry.target);}}),{threshold:.15});
  stages.forEach(stage=>entrance.observe(stage));
  enable(document.querySelector('.demo-section'));
  document.querySelector('.demo-caption').textContent=document.querySelector('.demo-caption').dataset.activeCaption;
  start();
})();
