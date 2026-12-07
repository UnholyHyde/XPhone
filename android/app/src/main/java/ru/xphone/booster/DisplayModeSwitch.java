package ru.xphone.booster;

import android.os.IBinder;
import android.view.Display;

/**
 * Работает только в службе Shizuku (права shell). Меняет настоящий режим экрана —
 * то же, что «Настройки → Дисплей → Разрешение экрана». Команда «cmd display
 * set-user-preferred-display-mode» на Samsung падает с SecurityException, а прямой
 * вызов службы display от имени shell проходит (проверено на S25 Ultra, Android 17).
 */
final class DisplayModeSwitch {
    static String set(int width, int height) {
        if (width < 240 || height < 240 || width > 8192 || height > 8192) return "DENIED";
        try {
            IBinder b = (IBinder) Class.forName("android.os.ServiceManager")
                    .getMethod("getService", String.class).invoke(null, "display");
            Object dm = Class.forName("android.hardware.display.IDisplayManager$Stub")
                    .getMethod("asInterface", IBinder.class).invoke(null, b);
            // Частоту оставляем ту, что выбрана у пользователя (обычно 120 Гц).
            float fps = 120f;
            Object current = dm.getClass().getMethod("getUserPreferredDisplayMode", int.class)
                    .invoke(dm, Display.DEFAULT_DISPLAY);
            if (current instanceof Display.Mode && ((Display.Mode) current).getRefreshRate() > 1)
                fps = ((Display.Mode) current).getRefreshRate();
            Display.Mode mode = Display.Mode.class.getConstructor(int.class, int.class, float.class)
                    .newInstance(width, height, fps);
            java.lang.reflect.Method setter = dm.getClass().getMethod("setUserPreferredDisplayMode", int.class, Display.Mode.class, boolean.class);
            // -1 — запомнить в настройках телефона; 0 — применить к встроенному экрану сразу.
            setter.invoke(dm, -1, mode, true);
            setter.invoke(dm, Display.DEFAULT_DISPLAY, mode, true);
            return "OK";
        } catch (java.lang.reflect.InvocationTargetException e) {
            return "ERROR: " + e.getCause();
        } catch (Exception e) {
            return "ERROR: " + e;
        }
    }
}
