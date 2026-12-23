window.createWatts=function(canvas,img,data=window.wattsData){
 const ctx=canvas.getContext('2d'),{width:w,height:h,columns,clips}=data;
 canvas.width=w;canvas.height=h;
 let name='idle',i=0,timer=0,paused=false;
 const reduce=matchMedia('(prefers-reduced-motion: reduce)');
 function paint(){
  clearTimeout(timer);
  const clip=clips[name],f=clip.start+i;
  ctx.clearRect(0,0,w,h);ctx.drawImage(img,(f%columns)*w,Math.floor(f/columns)*h,w,h,0,0,w,h);
  if(document.hidden||paused||reduce.matches)return;
  timer=setTimeout(()=>{if(i+1<clip.count){i++;paint()}else if(clip.loop){i=0;paint()}else if(clip.after!=='hold')play(clip.after)},clip.ms[i]);
 }
 function play(state){if(!Object.hasOwn(clips,state))return false;name=state;i=reduce.matches?Math.floor(clips[name].count/2):0;canvas.setAttribute('aria-label','Watts • '+name);paint();return true}
 function visibility(){clearTimeout(timer);if(!document.hidden)paint()}
 function motion(){play(name)}
 document.addEventListener('visibilitychange',visibility);reduce.addEventListener('change',motion);
 play(name);
 return {play,get state(){return name},pause(value=true){paused=value;paint()},destroy(){clearTimeout(timer);document.removeEventListener('visibilitychange',visibility);reduce.removeEventListener('change',motion)}}
};
