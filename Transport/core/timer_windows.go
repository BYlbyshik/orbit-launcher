package main

import (
	"syscall"
	"time"
	"unsafe"
)

// Use QPC for short RTT samples. The system wall clock can repeat on loopback.
var kernel = syscall.NewLazyDLL("kernel32.dll")
var qpc = kernel.NewProc("QueryPerformanceCounter")
var freq = func() int64 {
	var f int64
	kernel.NewProc("QueryPerformanceFrequency").Call(uintptr(unsafe.Pointer(&f)))
	return f
}()

func stamp() time.Duration {
	var ticks int64
	qpc.Call(uintptr(unsafe.Pointer(&ticks)))
	return time.Duration(ticks/freq)*time.Second + time.Duration(ticks%freq*1e9/freq)
}
