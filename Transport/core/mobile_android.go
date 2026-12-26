package main

/*
#include <stdlib.h>
#include <jni.h>
static const char* orbitChars(JNIEnv *env, jstring input) {
 return (*env)->GetStringUTFChars(env,input,NULL);
}
static void orbitRelease(JNIEnv *env,jstring input,const char *ptr){
 (*env)->ReleaseStringUTFChars(env,input,ptr);
}
static jstring orbitString(JNIEnv* env,const char* s) {
 return (*env)->NewStringUTF(env,s);
}
*/
import "C"

import (
	"context"
	"io"
	"os"
	"sync"
	"syscall"
	"unsafe"
)

var driverLicense []byte
var platformAdapter deviceFactory
var mobile struct {
	sync.Mutex
	p *panel
}

func main() {}
func jIn(env *C.JNIEnv, s C.jstring) string {
	if s == 0 {
		return ""
	}
	raw := C.orbitChars(env, s)
	if raw == nil {
		return ""
	}
	defer C.orbitRelease(env, s, raw)
	return C.GoString(raw)
}
func jOut(env *C.JNIEnv, s string) C.jstring {
	b := C.CString(s)
	defer C.free(unsafe.Pointer(b))
	return C.orbitString(env, b)
}

//export Java_lab_orbit_net_Lab_start
func Java_lab_orbit_net_Lab_start(env *C.JNIEnv, cls C.jobject, dir C.jstring) C.jstring {
	mobile.Lock()
	defer mobile.Unlock()
	if mobile.p == nil {
		p, err := startPanel(jIn(env, dir))
		if err != nil {
			return jOut(env, "")
		}
		mobile.p = p
	}
	return jOut(env, mobile.p.url)
}

//export Java_lab_orbit_net_Lab_stopLab
func Java_lab_orbit_net_Lab_stopLab(env *C.JNIEnv, cls C.jobject) {
	mobile.Lock()
	p := mobile.p
	mobile.p = nil
	mobile.Unlock()
	if p != nil {
		go p.shutdown()
	}
}

//export Java_lab_orbit_net_Lab_networkInfo
func Java_lab_orbit_net_Lab_networkInfo(env *C.JNIEnv, cls C.jobject) C.jstring {
	mobile.Lock()
	defer mobile.Unlock()
	var state NetworkState
	if mobile.p != nil {
		state = mobile.p.networkState()
	}
	return jOut(env, string(pack(state)))
}

//export Java_lab_orbit_net_Lab_vpnStart
func Java_lab_orbit_net_Lab_vpnStart(env *C.JNIEnv, cls C.jobject, fd C.jint, token C.jstring) C.jboolean {
	if fd < 0 {
		return 0
	}
	if syscall.SetNonblock(int(fd), true) != nil {
		syscall.Close(int(fd))
		return 0
	}
	f := os.NewFile(uintptr(fd), "OrbitVPN")
	if f == nil {
		syscall.Close(int(fd))
		return 0
	}
	mobile.Lock()
	defer mobile.Unlock()
	if mobile.p != nil && mobile.p.networkCommand(jIn(env, token), "start", func(context.Context, string, string) (io.ReadWriteCloser, error) { return f, nil }) {
		return 1
	}
	f.Close()
	return 0
}

//export Java_lab_orbit_net_Lab_vpnStop
func Java_lab_orbit_net_Lab_vpnStop(env *C.JNIEnv, cls C.jobject) {
	mobile.Lock()
	defer mobile.Unlock()
	if p := mobile.p; p != nil {
		p.networkCommand(p.networkState().Session, "stop", nil)
	}
}
