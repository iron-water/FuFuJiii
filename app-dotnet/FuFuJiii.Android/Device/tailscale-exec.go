package main

import (
	"bufio"
	"context"
	"encoding/json"
	"os"
	"time"

	_ "tailscale.com/feature/androidbin"
	"tailscale.com/tsnet"
	"tailscale.com/types/logger"
)

func main() {
	if len(os.Args) != 2 {
		return
	}

	input := bufio.NewScanner(os.Stdin)
	input.Buffer(make([]byte, 4096), 8192)
	if !input.Scan() {
		return
	}

	node := &tsnet.Server{
		Dir: os.Args[1], Hostname: "fufujiii-android", AuthKey: input.Text(),
		Logf: logger.Discard, UserLogf: logger.Discard,
	}
	output := json.NewEncoder(os.Stdout)
	if err := node.Start(); err != nil {
		output.Encode(map[string]int{"code": 1})
		return
	}
	node.AuthKey = ""
	defer func() {
		if node != nil {
			node.Close()
		}
	}()
	if output.Encode(map[string]int{"code": 0}) != nil {
		return
	}

	for input.Scan() {
		var result any
		exit := false
		switch input.Text() {
		case "status":
			client, err := node.LocalClient()
			if err == nil {
				ctx, cancel := context.WithTimeout(context.Background(), 10*time.Second)
				result, err = client.Status(ctx)
				cancel()
			}
			if err != nil {
				result = map[string]int{"code": 2}
			}
		case "proxy":
			address, credential, _, err := node.Loopback()
			if err != nil {
				result = map[string]int{"code": 3}
			} else {
				result = map[string]string{"address": address, "credential": credential}
			}
		case "quit":
			code := 0
			if err := node.Close(); err != nil {
				code = 4
			}
			node = nil
			result = map[string]int{"code": code}
			exit = true
		default:
			result = map[string]int{"code": 5}
		}
		if output.Encode(result) != nil || exit {
			return
		}
	}
}
