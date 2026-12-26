//go:build !windows

package main

import "time"

var origin = time.Now()

func stamp() time.Duration { return time.Since(origin) }
