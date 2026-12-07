package ru.xphone.booster;

import android.content.*;
import android.hardware.display.DisplayManager;
import android.view.Display;
import java.util.*;

/**
 * Разрешение экрана — по-настоящему, как в «Настройки → Дисплей → Разрешение экрана»
 * (через Shizuku). Раньше меняли только отрисовку («wm size»), но Android 17 держит
 * неизменяемые игры в размере режима экрана — игра сжималась в окошко посередине.
 */
final class DisplayResolution {
    static volatile boolean changing;
    static List<int[]> modes(Context c){
        Map<Integer,int[]> sizes=new TreeMap<>();
        Display display=display(c);
        if(display!=null)for(Display.Mode mode:display.getSupportedModes()){
            int w=Math.min(mode.getPhysicalWidth(),mode.getPhysicalHeight()),h=Math.max(mode.getPhysicalWidth(),mode.getPhysicalHeight());
            if(w>=240&&h<=16384)sizes.put(w,new int[]{w,h});
        }
        return new ArrayList<>(sizes.values());
    }
    private static Display display(Context c){return c.getSystemService(DisplayManager.class).getDisplay(Display.DEFAULT_DISPLAY);}
    /** Текущий режим экрана: {короткая, длинная} сторона. */
    static int[] activeMode(Context c){
        Display d=display(c);Display.Mode m=d==null?null:d.getMode();
        if(m==null)return null;
        return new int[]{Math.min(m.getPhysicalWidth(),m.getPhysicalHeight()),Math.max(m.getPhysicalWidth(),m.getPhysicalHeight())};
    }
    private static SharedPreferences originals(Context c){return c.getSharedPreferences("display_originals",Context.MODE_PRIVATE);}
    /** Осталась растяжка «wm size» от старой версии хаба. */
    static boolean hasChanges(Context c){return originals(c).contains("size");}
    static String select(Context c,int w,int h){
        if(!Shell.ready(c))return "Нужен запущенный Shizuku";
        if(modes(c).stream().noneMatch(m->m[0]==w&&m[1]==h))return "Телефон не сообщил такой размер экрана";
        // Сначала убираем старую растяжку, иначе она останется поверх нового режима.
        if(hasChanges(c)&&!restore(c))return "Не удалось убрать старое растяжение экрана";
        String result;
        changing=true;try{result=Shell.setDisplayMode(c,w,h);}finally{changing=false;}
        if(!"OK".equals(result))return "Телефон не дал сменить разрешение";
        for(int i=0;i<20;i++){
            int[] now=activeMode(c);
            if(now!=null&&now[0]==w&&now[1]==h)return "Разрешение экрана: "+w+" × "+h+". Открытую игру перезапустите";
            try{Thread.sleep(150);}catch(InterruptedException e){break;}
        }
        return "Разрешение запрошено: "+w+" × "+h+". Если не сменилось — выберите в настройках телефона";
    }
    private static String sizeCommand(String output){int[] o=DisplayGeometry.size(output,true);return o==null?"reset":o[0]+"x"+o[1];}
    private static String densityCommand(String output){int o=DisplayGeometry.density(output,true);return o==0?"reset":Integer.toString(o);}
    private static boolean restoreCommands(Context c,String size,String density){
        // Only validated numeric commands from wm output or our stored originals are accepted.
        if(size==null||density==null||!size.matches("reset|[0-9]{3,5}x[0-9]{3,5}")||!density.matches("reset|[0-9]{2,4}"))return false;
        changing=true;try{Shell.run(c,"wm size "+size+" && wm density "+density);}finally{changing=false;}
        return size.equals(sizeCommand(Shell.run(c,"wm size")))&&density.equals(densityCommand(Shell.run(c,"wm density")));
    }
    /** Убрать растяжку «wm size», если её когда-то поставила старая версия хаба. */
    static boolean restore(Context c){
        if(!hasChanges(c))return true;if(!Shell.ready(c))return false;
        SharedPreferences saved=originals(c);
        boolean ok=restoreCommands(c,saved.getString("size",null),saved.getString("density",null));
        if(ok)saved.edit().clear().commit();return ok;
    }
}
