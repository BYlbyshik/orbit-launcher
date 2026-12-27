package main

/*
#include <jni.h>
static jboolean orbitReceiveResult(JNIEnv *env, jobject sink, jboolean verified) {
    jclass type = (*env)->GetObjectClass(env, sink);
    jmethodID finish = type ? (*env)->GetMethodID(env, type, "finish", "(Z)Z") : NULL;
    jboolean ok = finish ? (*env)->CallBooleanMethod(env, sink, finish, verified) : JNI_FALSE;
    if ((*env)->ExceptionCheck(env)) {
        (*env)->ExceptionClear(env);
        return JNI_FALSE;
    }
    return ok;
}
*/
import "C"

import (
	"encoding/base64"
	"io"
	"os"
	"runtime"
	"syscall"
)

func currentMobilePanel() *panel {
	mobile.Lock()
	defer mobile.Unlock()
	return mobile.p
}

func mobileBulkEngine(session string) *Engine {
	if !validGroupID(session) {
		return nil
	}
	if e := androidGroup.peerEngine("", session); e != nil {
		return e
	}
	if p := currentMobilePanel(); p != nil {
		return p.Engine
	}
	return nil
}

// Android SAF documents are regular files or streams. Set nonblocking mode
// for pipes so that cancelling the transfer can interrupt blocked I/O.
func mobileDocument(fd C.jint) *os.File {
	if fd < 0 {
		return nil
	}
	raw := int(fd)
	var st syscall.Stat_t
	if syscall.Fstat(raw, &st) != nil {
		syscall.Close(raw)
		return nil
	}
	switch st.Mode & syscall.S_IFMT {
	case syscall.S_IFREG:
	case syscall.S_IFIFO, syscall.S_IFSOCK:
		if syscall.SetNonblock(raw, true) != nil {
			syscall.Close(raw)
			return nil
		}
	default:
		syscall.Close(raw)
		return nil
	}
	f := os.NewFile(uintptr(raw), "OrbitDocument")
	if f == nil {
		syscall.Close(raw)
	}
	return f
}

// Metadata strings may contain supplementary characters. JNI modified UTF-8
// is not standard UTF-8, so transport the small JSON/filename as ASCII.
//
//export Java_lab_orbit_net_Lab_bulkInfo
func Java_lab_orbit_net_Lab_bulkInfo(env *C.JNIEnv, cls C.jobject) C.jstring {
	p := currentMobilePanel()
	if p == nil {
		return jOut(env, "")
	}
	return jOut(env, base64.StdEncoding.EncodeToString(pack(p.bulkInfo())))
}

//export Java_lab_orbit_net_Lab_bulkChoose
func Java_lab_orbit_net_Lab_bulkChoose(env *C.JNIEnv, cls C.jobject, token, encoded C.jstring, size C.jlong, fd C.jint) C.jboolean {
	source := mobileDocument(fd)
	if source == nil {
		return 0
	}
	name, err := base64.StdEncoding.DecodeString(jIn(env, encoded))
	p := mobileBulkEngine(jIn(env, token))
	if err != nil || len(name) == 0 || len(name) > 1024 || size < 0 || p == nil {
		source.Close()
		return 0
	}
	// The engine owns source even when the offer became stale.
	if p.bulkChoose(jIn(env, token), string(name), int64(size), source) {
		return 1
	}
	return 0
}

//export Java_lab_orbit_net_Lab_bulkAccept
func Java_lab_orbit_net_Lab_bulkAccept(env *C.JNIEnv, cls C.jobject, token, id C.jstring, fd C.jint, sink C.jobject) C.jboolean {
	// Stay on the Java I/O worker that owns env and the local sink reference.
	// The network goroutine never enters Java or holds on to JNI objects.
	runtime.LockOSThread()
	defer runtime.UnlockOSThread()
	target := mobileDocument(fd)
	if target == nil {
		return 0
	}
	p := mobileBulkEngine(jIn(env, token))
	if p == nil || sink == 0 {
		target.Close()
		return 0
	}
	session, offer := jIn(env, token), jIn(env, id)
	closed := make(chan bool)
	committed := make(chan error, 1)
	// finish is called once, after Close, including rejection and cancellation.
	// Do not infer completion from the most recent (possibly unrelated) ID.
	go p.bulkAccept(session, offer, target, func(verified bool) error {
		closed <- verified
		return <-committed
	})
	verified := <-closed
	var ok C.jboolean
	if verified {
		ok = 1
	}
	if C.orbitReceiveResult(env, sink, ok) == 0 {
		committed <- io.ErrClosedPipe
		return 0
	}
	committed <- nil
	return ok
}
