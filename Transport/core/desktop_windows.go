package main

import (
	_ "embed"
	"fmt"
	"io"
	"os"
)

//go:embed Wintun-LICENSE.txt
var driverLicense []byte
var platformAdapter deviceFactory = openAdapter

func main() {
	if handleAdapterArgs() {
		return
	}
	if len(os.Args) != 1 {
		os.Exit(2)
	}
	p, err := startPanel(".")
	if err != nil {
		os.Exit(1)
	}
	defer p.shutdown()
	fmt.Println(p.url)
	io.Copy(io.Discard, os.Stdin)
}
