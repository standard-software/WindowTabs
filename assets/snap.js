/* Display geometry follows the application's common-scale map and 28/44/28 hit bands. */
(() => {
  const layouts = [
    [{x:0,y:0,w:1920,h:1080},{x:1920,y:0,w:1920,h:1080}],
    [{x:0,y:0,w:1920,h:1080},{x:0,y:1080,w:1920,h:1080}],
    [{x:0,y:420,w:1920,h:1080},{x:1920,y:0,w:1080,h:1920}]
  ];
  window.setupSnapWidget = (widget, onChoose, readSize) => {
    let mode=0,layoutIndex=0,current=0,placed=null;
    let size={w:1344,h:756};
    const board=widget.querySelector('.monitor-maps');
    const caption=widget.querySelector('.map-caption');
    const initialCaption=caption.dataset.activeCaption;
    const labels=widget.dataset;
    widget.querySelectorAll('.js-control').forEach(el=>el.hidden=false);
    function geometry(){
      const screens=layouts[layoutIndex];
      return {screens,w:Math.max(...screens.map(s=>s.x+s.w)),h:Math.max(...screens.map(s=>s.y+s.h))};
    }
    function destination(monitor,index){
      const {screens,w:totalW,h:totalH}=geometry();
      if(index==='desktop')return {x:0,y:0,w:totalW,h:totalH};
      const s=screens[monitor],ratio=mode?mode/100:.5;
      let w=s.w*ratio,h=s.h*ratio,x=s.x,y=s.y;
      if(!mode){
        const source=screens[current];
        const retained=readSize?readSize({w:totalW,h:totalH}):size;
        const width=retained.w*s.w/source.w,height=retained.h*s.h/source.h;
        w=width>=s.w-3?s.w/2:Math.min(width,s.w);
        h=height>=s.h-3?s.h/2:Math.min(height,s.h);
      }
      if([3,5].includes(index))h=s.h;
      if([1,7].includes(index))w=s.w;
      if(index===4){w=s.w;h=s.h;}
      if(index===10)h=s.h;
      if(index===11)w=s.w;
      if([2,5,8].includes(index))x+=s.w-w;
      if([6,7,8].includes(index))y+=s.h-h;
      if([1,7,9,10].includes(index))x+=(s.w-w)/2;
      if([3,5,9,11].includes(index))y+=(s.h-h)/2;
      return {x,y,w,h};
    }
    function name(index){
      return JSON.parse(labels.regions)[index];
    }
    function preview(monitor,index,commit=false){
      const result=destination(monitor,index);
      const {screens,w,h}=geometry();
      screens.forEach((screen,i)=>{
        const shade=board.querySelectorAll('.map-shade')[i];
        const left=Math.max(result.x,screen.x),top=Math.max(result.y,screen.y);
        const right=Math.min(result.x+result.w,screen.x+screen.w),bottom=Math.min(result.y+result.h,screen.y+screen.h);
        shade.hidden=right<=left||bottom<=top;
        shade.style.cssText=`left:${(left-screen.x)/screen.w*100}%;top:${(top-screen.y)/screen.h*100}%;width:${Math.max(0,right-left)/screen.w*100}%;height:${Math.max(0,bottom-top)/screen.h*100}%;`;
        shade.classList.toggle('committed',commit);
      });
      caption.textContent=index==='desktop'?labels.desktop:labels.monitor+' '+(monitor+1)+' · '+name(index)+(mode?' · '+mode+'%':'');
      widget.querySelectorAll('.snap-target').forEach(b=>b.classList.toggle('target-active',Number(b.dataset.monitor)===monitor&&Number(b.dataset.region)===index));
      if(commit){
        current=monitor;placed={monitor,index};size={w:result.w,h:result.h};
        board.querySelectorAll('.map-display').forEach((map,i)=>map.classList.toggle('current-display',i===current));
        widget.dispatchEvent(new CustomEvent('snapcommit',{detail:{text:caption.textContent}}));
        if(onChoose)onChoose({result,total:{w,h},monitor,index,layoutIndex});
      }
    }
    function hit(screen,x,y){
      const col=x<.28?0:x>=.72?2:1,row=y<.28?0:y>=.72?2:1;
      if(row===1&&col===1){if(!mode)return 4;if(y<.5)return 9;return x<.5?10:11;}
      if(mode||row===1||col===1)return row*3+col;
      const dx=Math.min(x,1-x)*screen.w,dy=Math.min(y,1-y)*screen.h;
      return dx<dy?3+col:row*3+1;
    }
    function icon(index){
      const angles=[-135,-90,-45,180,0,0,135,90,45];
      const path=index===4?'<rect x="4" y="4" width="16" height="16"/>':index===9?'<circle cx="12" cy="12" r="7"/><path d="M8 12h8M12 8v8"/>':index>=10?`<path transform="rotate(${index===11?90:0} 12 12)" d="M3 12h18M8 7l-5 5 5 5m8-10 5 5-5 5"/>`:`<path transform="rotate(${angles[index]} 12 12)" d="M4 12h16m-7-7 7 7-7 7"/>`;
      return `<svg viewBox="0 0 24 24" width="18" height="18" fill="none" stroke="currentColor" stroke-width="2" aria-hidden="true">${path}</svg>`;
    }
    function render(){
      const {screens,w,h}=geometry();
      widget.dataset.layout=layoutIndex;
      widget.dispatchEvent(new CustomEvent('layoutchange',{detail:{screens,w,h,layoutIndex}}));
      board.style.aspectRatio=w+'/'+h;
      board.replaceChildren();
      let touch=widget.querySelector('.touch-destinations');
      if(!touch){touch=document.createElement('div');touch.className='touch-destinations';board.after(touch);}
      touch.replaceChildren();
      screens.forEach((screen,monitor)=>{
        const map=document.createElement('div');map.className='map-display'+(monitor===current?' current-display':'');
        map.style.cssText=`left:${screen.x/w*100}%;top:${screen.y/h*100}%;width:${screen.w/w*100}%;height:${screen.h/h*100}%;`;
        const title=document.createElement('span');title.className='monitor-title';title.textContent=String(monitor+1);map.append(title);
        const shade=document.createElement('div');shade.className='map-shade';shade.hidden=true;map.append(shade);
        const targets=document.createElement('div');targets.className='monitor-grid';
        const cuts=[0,28,72,100];
        const make=(index,x,y,cw,ch)=>{
          const b=document.createElement('button');b.type='button';b.className='snap-target';b.dataset.monitor=monitor;b.dataset.region=index;b.innerHTML=icon(index);
          b.style.cssText=`left:${x}%;top:${y}%;width:${cw}%;height:${ch}%;`;
          b.setAttribute('aria-label',labels.monitor+' '+(monitor+1)+' · '+name(index)+(mode?' · '+mode+'%':''));
          b.addEventListener('focus',()=>preview(monitor,index));
          b.addEventListener('click',e=>{if(e.detail===0){e.stopPropagation();preview(monitor,index,true);}});
          targets.append(b);
        };
        for(let row=0;row<3;row++)for(let col=0;col<3;col++){
          const index=row*3+col,x=cuts[col],y=cuts[row],cw=cuts[col+1]-x,ch=cuts[row+1]-y;
          if(mode&&index===4){make(9,x,y,cw,ch/2);make(10,x,y+ch/2,cw/2,ch/2);make(11,x+cw/2,y+ch/2,cw/2,ch/2);}
          else if(mode||[1,3,4,5,7].includes(index))make(index,x,y,cw,ch);
        }
        map.append(targets);
        const region=e=>{const r=map.getBoundingClientRect();return hit(screen,Math.max(0,Math.min(.999,(e.clientX-r.left)/r.width)),Math.max(0,Math.min(.999,(e.clientY-r.top)/r.height)));};
        map.addEventListener('pointermove',e=>preview(monitor,region(e)));
        map.addEventListener('click',e=>{if(e.detail>0)preview(monitor,region(e),true);});
        map.addEventListener('pointerleave',()=>{if(placed)preview(placed.monitor,placed.index);else{map.querySelector('.map-shade').hidden=true;caption.textContent=initialCaption;widget.querySelectorAll('.target-active').forEach(b=>b.classList.remove('target-active'));}});
        board.append(map);
        const group=document.createElement('details');
        const titleRow=document.createElement('summary');titleRow.textContent=labels.monitor+' '+(monitor+1);group.append(titleRow);
        for(const index of (mode?[0,1,2,3,5,6,7,8,9,10,11]:[1,3,4,5,7])){
          const button=document.createElement('button');button.type='button';button.textContent=name(index);
          button.dataset.monitor=monitor;button.dataset.region=index;
          button.addEventListener('focus',()=>preview(monitor,index));
          button.addEventListener('click',()=>preview(monitor,index,true));group.append(button);
        }
        touch.append(group);
      });
      widget.querySelectorAll('[data-mode]').forEach(b=>b.setAttribute('aria-pressed',String(Number(b.dataset.mode)===mode)));
      widget.querySelectorAll('[data-layout]').forEach(b=>b.setAttribute('aria-pressed',String(Number(b.dataset.layout)===layoutIndex)));
      caption.textContent=initialCaption;
    }
    widget.querySelectorAll('[data-mode]').forEach(button=>button.addEventListener('click',()=>{mode=Number(button.dataset.mode);placed=null;render();}));
    widget.querySelectorAll('[data-layout]').forEach(button=>button.addEventListener('click',()=>{layoutIndex=Number(button.dataset.layout);placed=null;current=0;size={w:1344,h:756};render();}));
    const desktop=widget.querySelector('[data-destination=desktop]');
    desktop.addEventListener('pointerenter',()=>preview(current,'desktop'));desktop.addEventListener('focus',()=>preview(current,'desktop'));desktop.addEventListener('click',()=>preview(current,'desktop',true));
    render();
    if(widget.dataset.snapWidget==='feature'){mode=70;render();preview(1,3,true);}
    return {reset:(all=false)=>{if(all){layoutIndex=0;current=0;size={w:1344,h:756};}mode=0;placed=null;render();},place:(monitor,index,percent=50)=>{mode=percent;render();preview(monitor,index,true);}};
  };
})();
