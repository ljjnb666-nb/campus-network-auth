package main

import (
	"chezhi.local/windowsupdater/internal/wintransaction"
	"chezhi.local/windowsupdater/updatefeed"
)

func desktopProduct() string {
	if channel == updatefeed.PublicStable {
		return "CheZhiCampusPublic"
	}
	return legacyDesktopProduct
}

func transactionRootName() string {
	if channel == updatefeed.PublicStable {
		return "CheZhiCampusPublic.Update.Transactions"
	}
	return wintransaction.RootName
}
