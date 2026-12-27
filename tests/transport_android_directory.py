"""Cross the verified direct channel with one private network announcement.
Uses the isolated, synthetic phone prepared by transport_android_groups.
"""
import base64
import json
import tempfile
import time
import uuid
from contextlib import ExitStack
from pathlib import Path
from transport_android import start, pair, Mobile
from transport_android_groups import until, click
from transport_mesh import Node


def receive(page, verb, sec=25):
    deadline=time.monotonic()+sec
    while time.monotonic()<deadline:
        packets=page.evaluate("window.roomMessages.splice(0)")
        for session,payload in packets:
            msg=json.loads(base64.urlsafe_b64decode(payload+'='*(-len(payload)%4)))
            if msg['Type']==verb:
                return session,msg
        time.sleep(.2)
    raise TimeoutError("Missing signal "+verb)


def send(page, session, packet):
    payload=base64.urlsafe_b64encode(json.dumps(packet).encode()).decode().rstrip('=')
    if not page.evaluate('([s,p])=>window.orbitNetworkSend(s,p)',[session,payload]):
        raise RuntimeError("Signal was not accepted")


def check(phone,binary):
    with ExitStack() as stack:
        phone.launch()
        page=start(stack,binary,True)
        page.evaluate("()=>{window.roomMessages=[];window.orbitNetworkReceive=(s,p)=>window.roomMessages.push([s,p])}")
        pair(page,phone)
        phone.tap("Чаты")
        phone.locate("Собеседник Orbit")
        phone.tap("Собеседник Orbit")
        phone.locate("Видео")
        phone.tap("Сети")
        phone.locate("OrbitFixture")
        session,ad=receive(page,'show')
        assert ad['Name']=='OrbitFixture' and not ad['Internet'] and not ad['Code'] and not ad['Run']
        print('Network advertised over verified ORB3.',flush=True)
        request=dict(ad, Type="ask",Run=uuid.uuid4().hex)
        send(page,session,request)
        phone.locate(".*хочет войти")
        assert not page.evaluate("window.roomMessages.some(([s,p])=>p.length>500)")
        decline=phone.reveal('Отклонить')
        buttons=[n for n in phone.ui() if n['clickable']=='true' and n['text']=='Пригласить'
                 and phone.coords(n)[1]==phone.coords(decline)[1]]
        assert len(buttons)==1
        phone.tap(buttons[0])
        sid,offer=receive(page,'offer',20)
        assert session==sid and offer['Run']==request['Run']
        node=Node(binary,Path(stack.enter_context(tempfile.TemporaryDirectory())),'WithRequest').boot()
        stack.callback(node.close)
        node.request('answer',code=offer['Code'])
        until(node,lambda:node.pending.get('Code','').startswith('GA3.'))
        send(page,session,dict(request,Type='reply',Code=node.pending['Code']))
        until(node,lambda:node.pending.get('Stage')=='verify' and node.pending.get('Verify'))
        word=node.pending['Verify']
        if not any(word in phone.names(n) for n in phone.ui()):
            raise AssertionError('Verification mismatch')
        print('Verified both ends after automatic code exchange. No adapter started.',flush=True)
        click(phone,'Отменить')
        phone.locate('VPN выключен.*')


if __name__=="__main__":
    import argparse
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument("binary",type=Path)
    parser.add_argument("--adb",required=True,type=Path)
    parser.add_argument("--port",required=True,type=int)
    parser.add_argument("--serial",required=True)
    args=parser.parse_args()
    guest=Mobile(args.adb,args.port,args.serial,True,"3.0.5-preview.1")
    try:
        check(guest,args.binary)
    except Exception as error:
        # Keep test origins and private enrollment details out of failure logs.
        import traceback
        steps=[f"{frame.name}:{frame.lineno}" for frame in traceback.extract_tb(error.__traceback__)
               if Path(frame.filename)==Path(__file__)]
        raise SystemExit(f"FAIL {type(error).__name__} at {' > '.join(steps)}") from None
