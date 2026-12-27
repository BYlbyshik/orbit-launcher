package main

import (
	"bufio"
	_ "embed"
	"encoding/json"
	"fmt"
	"os"
)

//go:embed Wintun-LICENSE.txt
var driverLicense []byte
var platformAdapter deviceFactory = openAdapter

func main() {
	if handleAdapterArgs() {
		return
	}
	groupOnly := len(os.Args) == 2 && os.Args[1] == "--group"
	if !groupOnly && len(os.Args) != 1 {
		os.Exit(2)
	}
	p, err := startPanelMode(".", groupOnly)
	if err != nil {
		os.Exit(1)
	}
	defer p.shutdown()
	fmt.Println(p.url)
	scanner := bufio.NewScanner(os.Stdin)
	scanner.Buffer(make([]byte, 4096), 256*1024)
	for scanner.Scan() {
		if groupOnly {
			var input pickerInput
			if json.Unmarshal(scanner.Bytes(), &input) == nil {
				if e := p.group.picker(input.Session); e != nil {
					e.pickedFile(scanner.Bytes())
				}
			}
		} else {
			p.pickedFile(scanner.Bytes())
		}
	}
}
