/* Run before parsing photographs, after theme.js resolves the site preference. */
(() => {
  const shots=[];
  const theme=()=>document.documentElement.dataset.theme==='dark'?'dark':'light';
  function select(shot) {
    const mode=theme();
    if(shot.mode===mode)return;
    shot.mode=mode;
    const original=shot.urls[mode],delivery=shot.urls[mode+'Delivery'];
    shot.nodes.forEach(node=>{
      if(node.nodeType!==1)return;
      node.querySelectorAll('picture source').forEach(source=>{
        if(source.dataset.light){source.srcset=source.dataset[mode];return;}
        source.srcset=delivery;
        source.type=delivery.endsWith('.webp')?'image/webp':'image/png';
      });
      node.querySelectorAll('img').forEach(img=>{img.src=original;});
      if(node.matches('a.image-link'))node.href=original;
      node.querySelectorAll('a.image-link').forEach(link=>{link.href=original;});
      if(node.matches('video'))node.poster=original;
    });
  }
  window.mountThemeShot=script=>{
    const template=script.previousElementSibling;
    const fragment=template.content.cloneNode(true);
    const shot={nodes:[...fragment.childNodes],urls:{
      light:template.dataset.shotLight,dark:template.dataset.shotDark,
      lightDelivery:template.dataset.shotLightDelivery,darkDelivery:template.dataset.shotDarkDelivery
    }};
    select(shot);
    template.before(fragment);
    shots.push(shot);
  };
  window.updateThemeShots=()=>{
    shots.forEach(select);
    window.dispatchEvent(new Event('shot-theme-change'));
  };
})();
