package dev.orbit.launcher.mobile;

import android.content.Context;
import android.graphics.Canvas;
import android.graphics.Paint;
import android.view.View;

/** Small, single-colour 24dp menu symbols. The label is always a separate TextView. */
final class OrbitSymbol extends View {
    static final int CLOSE=1, NEXT=2, CHECK=3, PERSON=4, ADD=5, GROUP=6, CODE=7, CHAT=8,
            SETTINGS=9, LOOK=10, UPDATE=11, REFRESH=12, DELETE=13, COPY=14, BLOCK=15, EDIT=16,
            AUDIO=17, DISPLAY=18, NETWORK=19, CAMERA=20, PHOTO=21, FILE=22;
    private final int icon;
    private final Paint pen = new Paint(Paint.ANTI_ALIAS_FLAG);

    OrbitSymbol(Context context, int icon, int color) {
        super(context);
        this.icon = icon;
        pen.setStyle(Paint.Style.STROKE);
        pen.setColor(color);
        pen.setStrokeWidth(1.8f);
        pen.setStrokeCap(Paint.Cap.ROUND);
        pen.setStrokeJoin(Paint.Join.ROUND);
    }

    private void lines(Canvas c, float... xy) {
        for (int i = 2; i < xy.length; i += 2)
            c.drawLine(xy[i-2], xy[i-1], xy[i], xy[i+1], pen);
    }

    @Override protected void onDraw(Canvas c) {
        c.save();
        c.translate(getPaddingLeft(), getPaddingTop());
        c.scale((getWidth() - getPaddingLeft() - getPaddingRight()) / 24f,
                (getHeight() - getPaddingTop() - getPaddingBottom()) / 24f);
        switch (icon) {
            case CLOSE: lines(c,5,5,19,19); lines(c,5,19,19,5); break;
            case NEXT: lines(c,9,6,15,12,9,18); break;
            case CHECK: lines(c,4,12,10,18,20,6); break;
            case PERSON:
            case GROUP:
            case ADD:
                int x = icon == PERSON ? 12 : 9;
                c.drawCircle(x, 8, 4, pen);
                c.drawArc(x-7, 14, x+7, 26, 180, 180, false, pen);
                if (icon == ADD) {
                    lines(c,16,10,22,10); lines(c,19,7,19,13);
                } else if (icon == GROUP) {
                    c.drawArc(11,4,19,12,-70,140,false,pen);
                    c.drawArc(9,14,22,26,-67,65,false,pen);
                }
                break;
            case CODE:
                c.drawRoundRect(3,3,10,10,1,1,pen);
                c.drawRoundRect(14,3,21,10,1,1,pen);
                c.drawRoundRect(3,14,10,21,1,1,pen);
                lines(c,14,14,17,14,17,18,21,18,21,21);
                lines(c,14,20,14,21); c.drawPoint(21,14,pen);
                break;
            case CHAT:
                c.drawRoundRect(3,4,21,18,6,6,pen);
                lines(c,6,18,5,21,11,18);
                c.drawPoint(8,11,pen); c.drawPoint(12,11,pen); c.drawPoint(16,11,pen);
                break;
            case SETTINGS:
                for (int i = 0; i < 3; i++) {
                    int y = 5 + 7*i, a = i == 1 ? 15 : 9;
                    lines(c,3,y,a-3,y); c.drawCircle(a,y,2.4f,pen); lines(c,a+3,y,21,y);
                }
                break;
            case LOOK:
                c.drawCircle(12,12,9,pen);
                pen.setStyle(Paint.Style.FILL);
                c.drawArc(5,5,19,19,90,180,false,pen);
                pen.setStyle(Paint.Style.STROKE);
                break;
            case UPDATE:
                lines(c,12,3,12,15);
                lines(c,7,10,12,15,17,10);
                lines(c,4,15,4,20,20,20,20,15);
                break;
            case REFRESH:
                c.drawArc(4,4,20,20,-28,314,false,pen);
                lines(c,20,3,20,9,14,9);
                break;
            case DELETE:
                lines(c,3,6,21,6); lines(c,9,5,9,3,15,3,15,5);
                lines(c,5,6,6,21,18,21,19,6);
                lines(c,10,10,10,17); lines(c,14,10,14,17);
                break;
            case COPY:
                c.drawRoundRect(8,8,21,21,3,3,pen);
                lines(c,4,16,3,16,3,3,16,3,16,4);
                break;
            case BLOCK:
                c.drawCircle(12,12,9,pen); lines(c,6,6,18,18); break;
            case EDIT:
                lines(c,4,15,16,3,21,8,9,20,3,21,4,15);
                lines(c,14,5,19,10); break;
            case AUDIO:
                lines(c,9,17,9,6,20,3,20,15); c.drawCircle(6,17,3,pen); c.drawCircle(17,15,3,pen); break;
            case DISPLAY:
                c.drawRoundRect(2,4,22,17,3,3,pen);
                lines(c,12,17,12,21); lines(c,8,21,16,21); break;
            case NETWORK:
                c.drawCircle(12,5,3,pen); c.drawCircle(5,18,3,pen); c.drawCircle(19,18,3,pen);
                lines(c,10,8,6,15); lines(c,14,8,18,15); lines(c,8,18,16,18); break;
            case CAMERA:
                c.drawRoundRect(2,6,22,20,3,3,pen);
                lines(c,7,6,9,3,15,3,17,6);
                c.drawCircle(12,13,4,pen); break;
            case PHOTO:
                c.drawRoundRect(3,3,21,21,3,3,pen);
                c.drawCircle(9,9,2,pen); lines(c,5,20,15,10,21,16); break;
            case FILE:
                lines(c,5,3,14,3,20,9,20,21,5,21,5,3);
                lines(c,14,3,14,9,20,9); lines(c,9,14,15,14); lines(c,9,17,13,17); break;
        }
        c.restore();
    }
}
